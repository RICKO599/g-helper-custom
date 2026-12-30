namespace GHelper.Fan
{
    // Makes the GPU fan track the CPU fan speed (same speed, same moment).
    //
    // The EC runs each fan as its own closed loop on its own sensor and ignores the
    // fan-range endpoint (0x00110023) on this model, so the only channel that works is
    // the GPU fan curve itself: we rewrite it as a flat table where every output point
    // equals one duty value, so whatever the GPU sensor reads the EC lands on that duty.
    //
    // Two fans do NOT share a duty->RPM curve: measured on this unit, duty 25% gives the
    // CPU fan ~2400 RPM but the GPU fan ~3300 RPM, and the GPU has a ~1900 RPM floor as
    // soon as duty > 0 (duty 0 stops it). Converting the CPU duty directly therefore
    // always overshoots. Instead we keep a learned duty->RPM table for the GPU fan
    // (seeded from measurements, refined at runtime) and invert it: pick the duty whose
    // observed GPU RPM is closest to the target CPU RPM.
    //
    // The inverse is memoryless (duty is a pure function of the target speed), so unlike
    // an integrating closed loop it cannot wind up or diverge when the EC ramps slowly.
    public static class FanLinkControl
    {
        const int INTERVAL = 3000;   // sampling period
        const int TOLERANCE = 1;     // ±100 RPM counts as "in sync"

        static readonly byte[] temps = { 30, 40, 50, 60, 70, 80, 90, 100 };

        static System.Timers.Timer? timer;
        static readonly object gate = new object();
        static int lastPct = -1;          // duty currently written to the EC
        static int holdTicks;             // ticks since lastPct was written
        static double filteredFan = -1;   // low-passed CPU fan reading
        static readonly double[] learned = BuildDefaultTable();   // duty% -> GPU RPM/100

        public static bool Enabled => AppConfig.Is("fan_link_gpu");

        // Measured on GA401QM (RPM/100), see CHANGELOG/README.
        // duty 0 stops the GPU fan; 1%-3% already spins it at ~1900-2100 RPM.
        static double[] BuildDefaultTable()
        {
            int[] ad = { 0, 1, 4, 7, 10, 14, 18, 21, 25, 29, 33, 37, 41, 45, 47, 60, 100 };
            double[] ar = { 0, 19, 21, 23.5, 24.5, 27, 28.5, 30, 32.8, 35, 37, 38.8, 40.3, 42.8, 44.2, 51, 70 };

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

        // Refine the table from an actual (duty, observed RPM) pair
        static void Learn(int duty, int gpuFan)
        {
            if (duty < 0 || duty > 100 || gpuFan < 0) return;

            learned[duty] = learned[duty] * 0.75 + gpuFan * 0.25;

            // keep the curve monotonic so the inversion stays well defined
            for (int d = 1; d <= 100; d++)
                if (learned[d] < learned[d - 1]) learned[d] = learned[d - 1];
        }

        // Inverse lookup: smallest duty whose observed RPM is closest to target
        static int DutyFor(double target)
        {
            int best = 0;
            double bestErr = double.MaxValue;
            for (int d = 0; d <= 100; d++)
            {
                double err = Math.Abs(learned[d] - target);
                if (err < bestErr - 1e-9) { bestErr = err; best = d; }
            }
            return best;
        }

        // Called when something else (AutoFans on a mode/power change) has rewritten the GPU
        // curve, so the next tick repaints it even if the fan speeds did not move.
        public static void Invalidate()
        {
            lock (gate)
            {
                lastPct = -1;
                holdTicks = 0;
            }
            if (timer is not null && timer.Enabled) Tick();
        }

        public static void Apply()
        {
            lock (gate)
            {
                if (timer is null)
                {
                    timer = new System.Timers.Timer(INTERVAL);
                    timer.Elapsed += (_, _) => Tick();
                }
                timer.Enabled = true;
                lastPct = -1;
                holdTicks = 0;
                filteredFan = -1;
            }
            Tick();
        }

        public static void Stop()
        {
            if (timer is not null) timer.Enabled = false;
            Logger.WriteLine("FanLink: disabled, GPU curve restored");
            Restore();
        }

        // Hands the GPU fan back to its own curve
        public static void Restore()
        {
            lock (gate)
            {
                lastPct = -1;
                holdTicks = 0;
                filteredFan = -1;
            }
            try
            {
                byte[] gpuCurve = AppConfig.GetFanConfig(AsusFan.GPU);
                if (gpuCurve.Length == 16)
                    Program.acpi?.SetFanCurve(AsusFan.GPU, gpuCurve);
            }
            catch { }
        }

        static void Tick()
        {
            lock (gate)
            {
                try
                {
                    if (!Enabled) { lastPct = -1; holdTicks = 0; return; }
                    if (Program.acpi is null) return;

                    int cpuRaw = Program.acpi.GetFan(AsusFan.CPU);
                    int gpuFan = Program.acpi.GetFan(AsusFan.GPU);

                    // Learn only when the duty has been stable for a full tick (≥6 s since the
                    // write): the EC ramps the fan over a few seconds, an early sample would
                    // still show the previous speed and poison the table.
                    if (lastPct >= 0 && holdTicks >= 1)
                    {
                        Learn(lastPct, gpuFan);
                        holdTicks++;
                    }

                    int target;
                    if (cpuRaw < 0)
                    {
                        // GetFan reports -1 both for a fully stopped fan and for a failed read.
                        // Only treat it as stopped when the CPU is cool, otherwise keep last value.
                        filteredFan = -1;
                        float? cpuTemp = HardwareControl.GetCPUTemp();
                        if (cpuTemp is null || cpuTemp > 60) { holdTicks++; return; }
                        target = 0;
                    }
                    else
                    {
                        if (filteredFan < 0) filteredFan = cpuRaw;
                        else
                        {
                            // Asymmetric low-pass: 0.1 keeps a steady fan smooth. Only a big
                            // sustained load change (>1500 RPM away from the filtered value)
                            // switches to 0.5 so the GPU catches up in ~2 ticks instead of
                            // lagging ~30 s. The threshold must stay above the CPU fan's own
                            // idle jitter (measured 23-33, i.e. ±500 RPM around the mean),
                            // otherwise the filter starts amplifying that jitter.
                            double alpha = Math.Abs(cpuRaw - filteredFan) > 15 ? 0.5 : 0.1;
                            filteredFan += (cpuRaw - filteredFan) * alpha;
                        }
                        target = (int)Math.Round(filteredFan);
                    }

                    // Already in sync (±100 RPM): leave the duty alone
                    if (lastPct >= 0 && Math.Abs(gpuFan - target) <= TOLERANCE)
                    {
                        holdTicks++;
                        return;
                    }

                    int pct = DutyFor(target);

                    // Safety valve: a hot GPU must still be able to spin its fan up, otherwise
                    // a CPU-idle / GPU-loaded workload would cook the GPU.
                    float? gpuTemp = HardwareControl.GetGPUTemp();
                    if (gpuTemp is not null && gpuTemp > 0)
                    {
                        if (gpuTemp > 90) pct = Math.Max(pct, 80);
                        else if (gpuTemp > 80) pct = Math.Max(pct, 50);
                    }

                    pct = Math.Clamp(pct, 0, 100);

                    if (pct == lastPct)
                    {
                        holdTicks++;
                        return;
                    }

                    lastPct = pct;
                    holdTicks = 0;

                    int result = Program.acpi.SetFanCurve(AsusFan.GPU, FlatCurve(pct));
                    Logger.WriteLine($"FanLink: CPU {cpuRaw}->{target} / GPU {gpuFan} -> duty {pct}% [{(result == 1 ? "OK" : "FAIL " + result)}]");
                }
                catch { }
            }
        }

        // Every output point equals pct, so the EC produces pct for any GPU temperature
        static byte[] FlatCurve(int pct)
        {
            byte[] curve = new byte[16];
            for (int i = 0; i < 8; i++)
            {
                curve[i] = temps[i];
                curve[8 + i] = (byte)Math.Clamp(pct, 0, 100);
            }
            return curve;
        }
    }
}
