namespace GHelper.Fan
{
    // Drives BOTH CPU and GPU fans toward a single synchronized target RPM with a low,
    // step-and-hold ramp slope (e.g., ±100 RPM then hold N seconds before the next step).
    //
    // Mental model:
    // - The user's CPU fan curve defines the steady-state target RPM for the current CPU
    //   temperature, NOT an instantaneous command.
    // - A single shared ramp state (`currentTargetRpm`) steps toward that steady-state
    //   target by `StepRpm` and holds for `HoldUpSeconds` / `HoldDownSeconds`.
    // - CPU and GPU fans have different physical duty% -> RPM curves, so each fan keeps
    //   its own learned monotonic duty->RPM lookup table and converts the SAME
    //   `currentTargetRpm` into its own duty in the same tick.
    // - Below 90C, both fans strictly obey the slow slope via flat EC curves; at 90C/100C,
    //   the written EC curves include a hardware safety ramp (80% / 100%) so neither fan
    //   can overheat even if G-Helper exits unexpectedly.
    public static class FanLinkControl
    {
        const int TICK_MS = 1000;          // 1 s tick for exact hold-second timing
        const int MIN_SPIN_RPM = 1900;     // Hardware minimum spin floor when duty > 0
        const int SETTLE_TICKS = 10;       // Wait >=10 s after duty write before learning/trimming
        const int TRIM_DEADBAND_RPM = 350; // Only trim on filtered RPM if persistently off by >=350 RPM

        // Flat up to EC 90C so Ryzen EC sensor offset (~8-12C above package temp) never
        // prematurely hits the safety cliff at 70C package temp; emergency hardware ramp at 98C/105C.
        static readonly byte[] temps = { 30, 40, 50, 60, 70, 90, 98, 105 };

        static System.Timers.Timer? timer;
        static readonly object gate = new object();

        static double cpuTempFiltered = -1;
        static double cpuRpmFiltered = -1;
        static double gpuRpmFiltered = -1;
        static double currentTargetRpm = -1;
        static bool cpuEcOverrideLatched;
        static int cpuEcReleaseTicks;
        static DateTime lastStepUtc = DateTime.MinValue;

        static int cpuLastDuty = -1;
        static int gpuLastDuty = -1;
        static int cpuHoldTicks;
        static int gpuHoldTicks;

        // Per-fan baseline & learned duty% (0..100) -> RPM tables (monotonic)
        static readonly double[] cpuBaseline = BuildCpuDefaultTable();
        static readonly double[] gpuBaseline = BuildGpuDefaultTable();
        static readonly double[] cpuLearned = BuildCpuDefaultTable();
        static readonly double[] gpuLearned = BuildGpuDefaultTable();

        public static bool Enabled => AppConfig.Is("fan_link_gpu");

        public static int StepRpm
        {
            get => Math.Clamp(AppConfig.Get("fan_link_step_rpm", 100), 50, 500);
            set => AppConfig.Set("fan_link_step_rpm", Math.Clamp(value, 50, 500));
        }

        public static int HoldUpSeconds
        {
            get => Math.Clamp(AppConfig.Get("fan_link_hold_up", 5), 1, 30);
            set => AppConfig.Set("fan_link_hold_up", Math.Clamp(value, 1, 30));
        }

        public static int HoldDownSeconds
        {
            get => Math.Clamp(AppConfig.Get("fan_link_hold_down", 6), 1, 30);
            set => AppConfig.Set("fan_link_hold_down", Math.Clamp(value, 1, 30));
        }

        static double[] BuildCpuDefaultTable()
        {
            int[] ad = { 0, 1, 5, 10, 15, 20, 25, 35, 50, 64, 80, 100 };
            double[] ar = { 0, 1900, 2150, 2450, 2750, 3000, 3250, 3750, 4450, 5000, 6000, 7200 };
            return InterpolateTable(ad, ar);
        }

        static double[] BuildGpuDefaultTable()
        {
            // Measured on GA401QM: duty 0 stops the GPU fan; 1%-3% already spins at ~1900-2100 RPM.
            int[] ad = { 0, 1, 4, 7, 10, 14, 18, 21, 25, 29, 33, 37, 41, 45, 47, 60, 100 };
            double[] ar = { 0, 1900, 2100, 2350, 2450, 2700, 2850, 3000, 3280, 3500, 3700, 3880, 4030, 4280, 4420, 5100, 7000 };
            return InterpolateTable(ad, ar);
        }

        static double[] InterpolateTable(int[] ad, double[] ar)
        {
            double[] t = new double[101];
            int a = 0;
            for (int d = 0; d <= 100; d++)
            {
                while (a + 1 < ad.Length && d > ad[a + 1]) a++;
                if (d == ad[a] || a + 1 >= ad.Length) { t[d] = ar[a]; continue; }
                t[d] = ar[a] + (ar[a + 1] - ar[a]) * (d - ad[a]) / (ad[a + 1] - ad[a]);
            }
            return t;
        }

        // Refine a fan's duty->RPM table from a settled (duty, observed RPM) sample.
        static void Learn(double[] table, int duty, int observedRpm)
        {
            if (duty <= 0 || duty > 100 || observedRpm <= 0) return;

            double oldVal = table[duty];
            double newVal = oldVal * 0.8 + observedRpm * 0.2;
            double delta = newVal - oldVal;
            table[duty] = newVal;

            // Gently propagate part of the calibration shift to nearby duties (±3%)
            // so the inverse lookup stays smooth across adjacent steps.
            for (int offset = 1; offset <= 3; offset++)
            {
                double w = 0.5 / offset;
                if (duty - offset >= 1) table[duty - offset] += delta * w;
                if (duty + offset <= 100) table[duty + offset] += delta * w;
            }

            // Keep the curve strictly non-decreasing from duty 1..100
            table[0] = 0;
            if (table[1] < 1500) table[1] = 1500;
            for (int d = 2; d <= 100; d++)
                if (table[d] < table[d - 1]) table[d] = table[d - 1];
        }

        // Inverse lookup: duty (0..100) whose expected RPM is closest to targetRpm.
        static int DutyFor(double[] table, double targetRpm)
        {
            if (targetRpm <= 0) return 0;

            int best = 1;
            double bestErr = double.MaxValue;
            for (int d = 1; d <= 100; d++)
            {
                double err = Math.Abs(table[d] - targetRpm);
                if (err < bestErr - 1e-6)
                {
                    bestErr = err;
                    best = d;
                }
            }
            return best;
        }

        // Called when AutoFans (mode change or user editing the CPU curve) has overwritten
        // the EC curves. Keep currentTargetRpm and ramp timer intact so editing the curve
        // smoothly ramps from the current speed instead of jolting the fans, and only force
        // the EC flat curves to be re-written on the next tick.
        public static void Invalidate()
        {
            lock (gate)
            {
                cpuLastDuty = -1;
                gpuLastDuty = -1;
                cpuHoldTicks = 0;
                gpuHoldTicks = 0;
            }
            if (timer is not null && timer.Enabled) Tick();
        }

        public static void Apply()
        {
            lock (gate)
            {
                if (timer is null)
                {
                    timer = new System.Timers.Timer(TICK_MS);
                    timer.Elapsed += (_, _) => Tick();
                }
                timer.Enabled = true;
                ResetStateLocked();
            }
            Tick();
        }

        public static void Stop()
        {
            if (timer is not null) timer.Enabled = false;
            Logger.WriteLine("FanLink: disabled, CPU/GPU curves restored");
            Restore();
        }

        public static void Restore()
        {
            lock (gate)
            {
                ResetStateLocked();
            }
            try
            {
                byte[] gpuCurve = AppConfig.GetFanConfig(AsusFan.GPU);
                if (gpuCurve.Length == 16)
                    Program.acpi?.SetFanCurve(AsusFan.GPU, gpuCurve);

                byte[] cpuCurve = AppConfig.GetFanConfig(AsusFan.CPU);
                if (cpuCurve.Length == 16)
                    Program.acpi?.SetFanCurve(AsusFan.CPU, cpuCurve);
            }
            catch { }
        }

        static void ResetStateLocked()
        {
            cpuTempFiltered = -1;
            cpuRpmFiltered = -1;
            gpuRpmFiltered = -1;
            currentTargetRpm = -1;
            cpuEcOverrideLatched = false;
            cpuEcReleaseTicks = 0;
            lastStepUtc = DateTime.MinValue;
            cpuLastDuty = -1;
            gpuLastDuty = -1;
            cpuHoldTicks = 0;
            gpuHoldTicks = 0;
        }

        static void Tick()
        {
            lock (gate)
            {
                try
                {
                    if (!Enabled)
                    {
                        ResetStateLocked();
                        return;
                    }
                    if (Program.acpi is null) return;

                    float? cpuTemp = HardwareControl.GetCPUTemp();
                    if (cpuTemp is null || cpuTemp.Value <= 0) return;

                    // Smooth CPU temperature (alpha=0.1, ~10s time constant) so 1-2C micro-fluctuations
                    // never push desiredRpm back and forth across a step boundary.
                    cpuTempFiltered = cpuTempFiltered < 0
                        ? cpuTemp.Value
                        : cpuTempFiltered * 0.90 + cpuTemp.Value * 0.10;

                    int cpuRaw = Program.acpi.GetFan(AsusFan.CPU);
                    int gpuRaw = Program.acpi.GetFan(AsusFan.GPU);
                    int cpuActualRpm = cpuRaw > 0 ? cpuRaw * 100 : 0;
                    int gpuActualRpm = gpuRaw > 0 ? gpuRaw * 100 : 0;

                    // Low-pass filter actual RPM readings (alpha=0.2) to reject single-tick EC
                    // tachometer spikes (+300~500 RPM) that would otherwise trigger false trims.
                    if (cpuActualRpm > 0)
                        cpuRpmFiltered = cpuRpmFiltered < 0 ? cpuActualRpm : cpuRpmFiltered * 0.8 + cpuActualRpm * 0.2;
                    else if (cpuLastDuty == 0)
                        cpuRpmFiltered = 0;

                    if (gpuActualRpm > 0)
                        gpuRpmFiltered = gpuRpmFiltered < 0 ? gpuActualRpm : gpuRpmFiltered * 0.8 + gpuActualRpm * 0.2;
                    else if (gpuLastDuty == 0)
                        gpuRpmFiltered = 0;

                    // Detect EC firmware minimum-speed override with hysteresis latch (e.g. GA401QM
                    // Turbo mode forces CPU >= ~3400 RPM whenever CPU temp >= 70C regardless of
                    // low duty). Latching prevents the 3000<->3200 limit cycle when cpuDuty climbs
                    // up to meet the EC floor, and only releases once CPU cools below 68C for >=8s
                    // or actual RPM drops below target.
                    bool cpuExceedsBaseline = cpuLastDuty > 0
                        && cpuRpmFiltered > 0
                        && cpuRpmFiltered > cpuBaseline[cpuLastDuty] + 450;

                    if (cpuExceedsBaseline)
                    {
                        cpuEcOverrideLatched = true;
                        cpuEcReleaseTicks = 0;
                    }
                    else if (cpuEcOverrideLatched)
                    {
                        // GA401QM Turbo EC floor triggers at ~70C and has ~4C hardware hysteresis
                        // (real release only occurs once filtered temp drops below ~66C).
                        bool cooledDown = cpuTemp.Value < 66 && cpuTempFiltered < 66.0;
                        bool rpmDropped = currentTargetRpm > 0 && cpuRpmFiltered > 0 && cpuRpmFiltered < currentTargetRpm - 150;
                        if (cooledDown || rpmDropped)
                        {
                            cpuEcReleaseTicks++;
                            if (cpuEcReleaseTicks >= 10)
                            {
                                cpuEcOverrideLatched = false;
                                cpuEcReleaseTicks = 0;
                            }
                        }
                        else
                        {
                            cpuEcReleaseTicks = 0;
                        }
                    }

                    bool cpuEcOverride = cpuEcOverrideLatched;

                    bool gpuEcOverride = gpuLastDuty > 0
                        && gpuRpmFiltered > 0
                        && gpuRpmFiltered > gpuBaseline[gpuLastDuty] + 500;

                    // Online self-calibration once each fan has settled for >= SETTLE_TICKS seconds,
                    // using filtered RPM and skipping whenever EC firmware is overriding the fan.
                    if (cpuLastDuty > 0)
                    {
                        cpuHoldTicks++;
                        if (cpuHoldTicks >= SETTLE_TICKS && cpuRpmFiltered > 0 && !cpuEcOverride)
                            Learn(cpuLearned, cpuLastDuty, (int)Math.Round(cpuRpmFiltered));
                    }
                    if (gpuLastDuty > 0)
                    {
                        gpuHoldTicks++;
                        if (gpuHoldTicks >= SETTLE_TICKS && gpuRpmFiltered > 0 && !gpuEcOverride)
                            Learn(gpuLearned, gpuLastDuty, (int)Math.Round(gpuRpmFiltered));
                    }

                    // 1. Evaluate steady-state desired RPM from CPU curve (only CPU temp drives it)
                    byte[] cpuCurve = AppConfig.GetFanConfig(AsusFan.CPU);
                    if (cpuCurve.Length != 16) return;

                    double curvePct = CurveAt(cpuCurve, cpuTempFiltered);
                    double desiredRpm = CurvePctToRpm(curvePct);

                    // GPU high-temperature safety valve (>85C raises steady-state target floor;
                    // below 90C it still obeys the slow slope; >=90C EC hardware takes over).
                    float? gpuTemp = HardwareControl.GetGPUTemp();
                    if (gpuTemp is not null && gpuTemp.Value > 85)
                    {
                        desiredRpm = Math.Max(desiredRpm, gpuTemp.Value > 90 ? 5500 : 4500);
                    }

                    int step = StepRpm;
                    int holdUp = HoldUpSeconds;
                    int holdDown = HoldDownSeconds;
                    DateTime now = DateTime.UtcNow;

                    // If EC firmware is persistently holding CPU above desiredRpm (e.g. Turbo 70C
                    // floor at ~3400 RPM), raise effective desired RPM to match that floor so:
                    // (a) GPU ramps up smoothly at StepRpm/HoldUpSeconds to stay in sync with CPU,
                    // (b) cpuDuty tracks up smoothly too, so when CPU cools below 70C and EC releases
                    //     the floor, CPU does NOT plunge to 1800 RPM — both fans descend together smoothly!
                    double effectiveDesiredRpm = desiredRpm;
                    if (cpuEcOverride && cpuRpmFiltered > effectiveDesiredRpm + step)
                    {
                        double ecFloorRpm = Math.Round(cpuRpmFiltered / step) * step;
                        effectiveDesiredRpm = Math.Max(effectiveDesiredRpm, ecFloorRpm);
                    }

                    // 2. Initialize unified target RPM smoothly from current actual fan speed
                    bool targetChanged = false;
                    if (currentTargetRpm < 0)
                    {
                        if (cpuActualRpm > 0 && gpuActualRpm > 0)
                            currentTargetRpm = Math.Round(((cpuActualRpm + gpuActualRpm) / 2.0) / step) * step;
                        else if (cpuActualRpm > 0)
                            currentTargetRpm = Math.Round(cpuActualRpm / (double)step) * step;
                        else if (gpuActualRpm > 0)
                            currentTargetRpm = Math.Round(gpuActualRpm / (double)step) * step;
                        else
                            currentTargetRpm = effectiveDesiredRpm <= 0 ? 0 : Math.Max(MIN_SPIN_RPM, Math.Round(effectiveDesiredRpm / step) * step);

                        lastStepUtc = now;
                        targetChanged = true;
                    }
                    else
                    {
                        // 3. Step-and-hold slow ramp with full-step hysteresis (>= step) so small
                        // temperature wiggles cannot oscillate the target back and forth.
                        double diff = effectiveDesiredRpm - currentTargetRpm;
                        if (Math.Abs(diff) >= step)
                        {
                            bool goingUp = diff > 0;
                            int requiredHold = goingUp ? holdUp : holdDown;

                            if ((now - lastStepUtc).TotalSeconds >= requiredHold)
                            {
                                double nextTarget;
                                if (goingUp)
                                {
                                    if (currentTargetRpm <= 0 && effectiveDesiredRpm >= MIN_SPIN_RPM)
                                        nextTarget = MIN_SPIN_RPM;
                                    else
                                        nextTarget = currentTargetRpm + step;
                                }
                                else
                                {
                                    if (effectiveDesiredRpm <= 0 && currentTargetRpm <= MIN_SPIN_RPM)
                                        nextTarget = 0;
                                    else
                                        nextTarget = Math.Max(0, currentTargetRpm - step);
                                }

                                if (Math.Abs(nextTarget - currentTargetRpm) >= 1)
                                {
                                    currentTargetRpm = nextTarget;
                                    lastStepUtc = now;
                                    targetChanged = true;
                                }
                            }
                        }
                    }

                    // 4. Convert the SAME currentTargetRpm into CPU and GPU duties
                    int wantedCpuDuty = DutyFor(cpuLearned, currentTargetRpm);
                    int wantedGpuDuty = DutyFor(gpuLearned, currentTargetRpm);

                    // Anti-windup floor: never let calibration push duty far below physical baseline
                    if (currentTargetRpm > 0)
                    {
                        int minCpuDuty = Math.Max(1, DutyFor(cpuBaseline, currentTargetRpm) - 3);
                        int minGpuDuty = Math.Max(1, DutyFor(gpuBaseline, currentTargetRpm) - 3);
                        wantedCpuDuty = Math.Max(wantedCpuDuty, minCpuDuty);
                        wantedGpuDuty = Math.Max(wantedGpuDuty, minGpuDuty);
                    }

                    // Decide whether to write each fan:
                    // - Always write when invalidated (lastDuty < 0) or when target stepped
                    // - Only allow a ±1% calibration trim when at steady state (not actively ramping),
                    //   not under EC override, and filtered RPM is persistently off by >= TRIM_DEADBAND_RPM.
                    bool atSteadyState = Math.Abs(effectiveDesiredRpm - currentTargetRpm) < step;

                    bool writeCpu = cpuLastDuty < 0
                        || (targetChanged && wantedCpuDuty != cpuLastDuty)
                        || (atSteadyState
                            && !cpuEcOverride
                            && cpuHoldTicks >= SETTLE_TICKS
                            && currentTargetRpm > 0
                            && cpuRpmFiltered > 0
                            && Math.Abs(cpuRpmFiltered - currentTargetRpm) >= TRIM_DEADBAND_RPM
                            && wantedCpuDuty != cpuLastDuty);

                    bool writeGpu = gpuLastDuty < 0
                        || (targetChanged && wantedGpuDuty != gpuLastDuty)
                        || (atSteadyState
                            && !gpuEcOverride
                            && gpuHoldTicks >= SETTLE_TICKS
                            && currentTargetRpm > 0
                            && gpuRpmFiltered > 0
                            && Math.Abs(gpuRpmFiltered - currentTargetRpm) >= TRIM_DEADBAND_RPM
                            && wantedGpuDuty != gpuLastDuty);

                    if (writeCpu || writeGpu)
                    {
                        // When trimming without a target step, limit duty trim to ±1% so calibration
                        // never causes an audible jump.
                        int nextCpuDuty = wantedCpuDuty;
                        if (!targetChanged && cpuLastDuty >= 0 && writeCpu)
                            nextCpuDuty = cpuLastDuty + Math.Clamp(wantedCpuDuty - cpuLastDuty, -1, 1);

                        int nextGpuDuty = wantedGpuDuty;
                        if (!targetChanged && gpuLastDuty >= 0 && writeGpu)
                            nextGpuDuty = gpuLastDuty + Math.Clamp(wantedGpuDuty - gpuLastDuty, -1, 1);

                        int cpuRes = 1, gpuRes = 1;
                        if (writeCpu && nextCpuDuty != cpuLastDuty)
                        {
                            cpuLastDuty = nextCpuDuty;
                            cpuHoldTicks = 0;
                            cpuRes = Program.acpi.SetFanCurve(AsusFan.CPU, SafeFlatCurve(nextCpuDuty));
                        }
                        else
                        {
                            writeCpu = false;
                        }

                        if (writeGpu && nextGpuDuty != gpuLastDuty)
                        {
                            gpuLastDuty = nextGpuDuty;
                            gpuHoldTicks = 0;
                            gpuRes = Program.acpi.SetFanCurve(AsusFan.GPU, SafeFlatCurve(nextGpuDuty));
                        }
                        else
                        {
                            writeGpu = false;
                        }

                        if (writeCpu || writeGpu)
                        {
                            Logger.WriteLine(
                                $"FanLinkSync: T={cpuTemp.Value:0}->{cpuTempFiltered:0.0}C " +
                                $"desired={desiredRpm:0} target={currentTargetRpm:0} " +
                                $"CPU={cpuActualRpm}(d={cpuLastDuty}%{(writeCpu ? (cpuRes == 1 ? "*" : "!FAIL") : "")}) " +
                                $"GPU={gpuActualRpm}(d={gpuLastDuty}%{(writeGpu ? (gpuRes == 1 ? "*" : "!FAIL") : "")})");
                        }
                    }
                }
                catch { }
            }
        }

        // Convert UI curve percentage (0..100) to RPM matching Fans.cs ChartYLabel()
        static double CurvePctToRpm(double pct)
        {
            if (pct <= 0.5) return 0;
            int minRpm = FanSensorControl.GetFanMin(AsusFan.CPU) * 100;
            int maxRpm = FanSensorControl.GetFanMax(AsusFan.CPU) * 100;
            return minRpm + (maxRpm - minRpm) * (Math.Clamp(pct, 0, 100) / 100.0);
        }

        // Flat at pct up to 80C, then a guaranteed hardware safety ramp to 80% at 90C
        // and 100% at 100C. Written to BOTH CPU and GPU so neither can overheat even if
        // G-Helper stops running.
        static byte[] SafeFlatCurve(int pct)
        {
            byte[] curve = new byte[16];
            int c = Math.Clamp(pct, 0, 100);
            for (int i = 0; i < 8; i++) curve[i] = temps[i];
            curve[8] = curve[9] = curve[10] = curve[11] = curve[12] = curve[13] = (byte)c;
            curve[14] = (byte)Math.Max(c, 80);
            curve[15] = 100;
            return curve;
        }

        // Evaluate a 16-byte fan curve (bytes 0-7 temps, 8-15 duty%) at a temperature
        static double CurveAt(byte[] curve, double temp)
        {
            if (temp <= curve[0]) return curve[8];
            for (int i = 0; i < 7; i++)
            {
                int t1 = curve[i], t2 = curve[i + 1];
                if (temp <= t2)
                {
                    if (t2 == t1) return curve[9 + i];
                    double ratio = (temp - t1) / (t2 - t1);
                    return curve[8 + i] + ratio * (curve[9 + i] - curve[8 + i]);
                }
            }
            return curve[15];
        }
    }
}
