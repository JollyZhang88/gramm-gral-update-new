#region Copyright
///<remarks>
/// <Graz Lagrangian Particle Dispersion Model>
/// Copyright (C) [2019] [Dietmar Oettl, Markus Kuntner]
/// This program is free software: you can redistribute it and/or modify it under
/// the terms of the GNU General Public License as published by the Free Software Foundation.
///</remarks>
#endregion

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace GRAL_2001
{
    /// <summary>
    /// One particle contribution to an instantaneous dense-gas column.  Height is
    /// measured above local terrain and rhoBulk is the particle five-equation bulk
    /// density.  Mass is deliberately a validity gate, not an averaging weight.
    /// </summary>
    internal readonly struct DenseColumnParticleSample
    {
        internal readonly int ParticleId;
        internal readonly int CellX;
        internal readonly int CellY;
        internal readonly double TimeSeconds;
        internal readonly float HeightAboveTerrain;
        internal readonly float RhoBulk;
        internal readonly double Mass;
        internal readonly bool Active;
        internal readonly Program.DensePhase Phase;

        internal DenseColumnParticleSample(
            int particleId,
            int cellX,
            int cellY,
            double timeSeconds,
            float heightAboveTerrain,
            float rhoBulk,
            double mass,
            bool active,
            Program.DensePhase phase)
        {
            ParticleId = particleId;
            CellX = cellX;
            CellY = cellY;
            TimeSeconds = timeSeconds;
            HeightAboveTerrain = heightAboveTerrain;
            RhoBulk = rhoBulk;
            Mass = mass;
            Active = active;
            Phase = phase;
        }
    }

    internal readonly struct DenseColumnValue
    {
        internal readonly float H;
        internal readonly float RhoBulk;
        internal readonly float BuoyancyExcess;
        internal readonly int ParticleCount;

        internal DenseColumnValue(float h, float rhoBulk, float buoyancyExcess, int particleCount)
        {
            H = h;
            RhoBulk = rhoBulk;
            BuoyancyExcess = buoyancyExcess;
            ParticleCount = particleCount;
        }

        internal bool HasData => ParticleCount > 0;
    }

    internal readonly struct DenseColumnPhysicsInputs
    {
        internal readonly bool DenseFeedbackActive;
        internal readonly bool UsesCollectiveColumn;
        internal readonly bool UsedLocalFallback;
        internal readonly float H;
        internal readonly float RhoBulk;
        internal readonly float BuoyancyExcess;
        internal readonly int ParticleCount;

        internal DenseColumnPhysicsInputs(
            bool denseFeedbackActive,
            bool usesCollectiveColumn,
            bool usedLocalFallback,
            float h,
            float rhoBulk,
            float buoyancyExcess,
            int particleCount)
        {
            DenseFeedbackActive = denseFeedbackActive;
            UsesCollectiveColumn = usesCollectiveColumn;
            UsedLocalFallback = usedLocalFallback;
            H = h;
            RhoBulk = rhoBulk;
            BuoyancyExcess = buoyancyExcess;
            ParticleCount = particleCount;
        }
    }

    /// <summary>
    /// Immutable, double-buffer-friendly instantaneous column field.  Raw cells keep
    /// particle sums and counts; a 3x3 query pools those raw sums before dividing, so
    /// sparsely populated cells are never given the same weight as dense cells.
    /// </summary>
    internal sealed class DenseColumnSnapshot
    {
        private struct Aggregate
        {
            internal KahanSum SumH;
            internal KahanSum SumRho;
            internal int Count;

            internal void Add(float height, float rho)
            {
                SumH.Add(height);
                SumRho.Add(rho);
                checked { Count++; }
            }
        }

        private readonly int Width;
        private readonly int Height;
        private readonly Aggregate[] Cells;
        private readonly bool Smooth3x3;

        internal double PublishedTimeSeconds { get; }
        internal int ContributingParticleCount { get; }

        private DenseColumnSnapshot(
            int width,
            int height,
            double publishedTimeSeconds,
            bool smooth3x3,
            Aggregate[] cells,
            int contributingParticleCount)
        {
            Width = width;
            Height = height;
            PublishedTimeSeconds = publishedTimeSeconds;
            Smooth3x3 = smooth3x3;
            Cells = cells;
            ContributingParticleCount = contributingParticleCount;
        }

        internal static DenseColumnSnapshot Empty(int width, int height, double publishedTimeSeconds, bool smooth3x3)
        {
            ValidateDimensions(width, height);
            return new DenseColumnSnapshot(width, height, publishedTimeSeconds, smooth3x3,
                new Aggregate[checked(width * height)], 0);
        }

        internal static DenseColumnSnapshot Build(
            int width,
            int height,
            double publishedTimeSeconds,
            bool smooth3x3,
            IEnumerable<DenseColumnParticleSample> samples)
        {
            ValidateDimensions(width, height);
            if (!double.IsFinite(publishedTimeSeconds) || publishedTimeSeconds < 0.0)
                throw new ArgumentOutOfRangeException(nameof(publishedTimeSeconds));
            if (samples == null)
                throw new ArgumentNullException(nameof(samples));

            Aggregate[] cells = new Aggregate[checked(width * height)];
            int accepted = 0;
            foreach (DenseColumnParticleSample sample in samples.OrderBy(item => item.ParticleId))
            {
                if (!sample.Active || !(sample.Mass > 0.0) || !double.IsFinite(sample.Mass))
                    continue;
                if (sample.Phase == Program.DensePhase.Neutral)
                    continue;
                if (!double.IsFinite(sample.TimeSeconds) || sample.TimeSeconds > publishedTimeSeconds + 1e-10)
                    continue;
                if (sample.CellX < 0 || sample.CellX >= width || sample.CellY < 0 || sample.CellY >= height)
                    continue;
                if (!float.IsFinite(sample.HeightAboveTerrain) || sample.HeightAboveTerrain < 0f ||
                    !float.IsFinite(sample.RhoBulk) || sample.RhoBulk <= 0f)
                    continue;

                int index = checked(sample.CellY * width + sample.CellX);
                cells[index].Add(sample.HeightAboveTerrain, sample.RhoBulk);
                checked { accepted++; }
            }

            return new DenseColumnSnapshot(width, height, publishedTimeSeconds, smooth3x3, cells, accepted);
        }

        internal DenseColumnValue Sample(int cellX, int cellY, float rhoAir)
        {
            if (cellX < 0 || cellX >= Width || cellY < 0 || cellY >= Height)
                return new DenseColumnValue(0f, rhoAir, 0f, 0);
            if (!float.IsFinite(rhoAir) || rhoAir <= 0f)
                throw new ArgumentOutOfRangeException(nameof(rhoAir));

            int xMin = Smooth3x3 ? Math.Max(0, cellX - 1) : cellX;
            int xMax = Smooth3x3 ? Math.Min(Width - 1, cellX + 1) : cellX;
            int yMin = Smooth3x3 ? Math.Max(0, cellY - 1) : cellY;
            int yMax = Smooth3x3 ? Math.Min(Height - 1, cellY + 1) : cellY;

            KahanSum sumH = default;
            KahanSum sumRho = default;
            int count = 0;
            for (int y = yMin; y <= yMax; y++)
            {
                for (int x = xMin; x <= xMax; x++)
                {
                    Aggregate cell = Cells[y * Width + x];
                    if (cell.Count <= 0)
                        continue;
                    sumH.Add(cell.SumH.Value);
                    sumRho.Add(cell.SumRho.Value);
                    checked { count += cell.Count; }
                }
            }

            if (count <= 0)
                return new DenseColumnValue(0f, rhoAir, 0f, 0);

            float h = (float)(sumH.Value / count);
            float rho = (float)(sumRho.Value / count);
            float excess = MathF.Max(0f, (rho - rhoAir) / MathF.Max(1e-6f, rhoAir));
            return new DenseColumnValue(h, rho, excess, count);
        }

        internal IEnumerable<(int CellId, double SumH, double SumRho, int Count)> EnumerateRawCells()
        {
            for (int cellId = 0; cellId < Cells.Length; cellId++)
            {
                Aggregate cell = Cells[cellId];
                if (cell.Count > 0)
                    yield return (cellId, cell.SumH.Value, cell.SumRho.Value, cell.Count);
            }
        }

        private static void ValidateDimensions(int width, int height)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException($"Dense-column dimensions must be positive, got {width}x{height}.");
            long cells = (long)width * height;
            if (cells > int.MaxValue)
                throw new InvalidDataException($"Dense-column grid {width}x{height} exceeds the supported memory index range.");
        }
    }

    internal struct KahanSum
    {
        private double Sum;
        private double Compensation;

        internal double Value => Sum + Compensation;

        internal void Add(double value)
        {
            if (!double.IsFinite(value))
                throw new InvalidDataException("A deterministic accumulator received NaN or Infinity.");
            double next = Sum + value;
            if (Math.Abs(Sum) >= Math.Abs(value))
                Compensation += (Sum - next) + value;
            else
                Compensation += (value - next) + Sum;
            Sum = next;
        }
    }

    internal static class DenseColumnRuntime
    {
        private const double BoundaryTolerance = 1e-10;

        internal static bool TryHandleCommand(string[] args, out int exitCode)
        {
            exitCode = 0;
            if (args == null || args.Length != 2 ||
                !string.Equals(args[0], "dense-column", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(args[1], "selftest", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                RunSelfTest();
                Console.WriteLine("DenseColumn self-test passed: ParticleCount means, pooled 3x3 smoothing, phase routing, causal boundaries, arbitrary duration, finite-value gates, and compensated summation.");
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("DenseColumn self-test failed: " + ex.Message);
                exitCode = 1;
                return true;
            }
        }

        /// <summary>
        /// Reads only the three inputs needed for the mandated legacy/multicore guard.
        /// It is called before GRAL deletes or creates any output file.
        /// </summary>
        internal static bool TryValidateBeforeAnyOutput(out string error)
        {
            error = string.Empty;
            try
            {
                Program.DenseColumnCouplingModeKind couplingMode = Program.DenseColumnCouplingModeKind.LegacyOnline;
                int gasMode = 0;
                if (File.Exists("densegas.cfg"))
                {
                    foreach ((string key, string value) in ReadKeyValueFile("densegas.cfg"))
                    {
                        if (key.Equals("DenseColumnCouplingMode", StringComparison.OrdinalIgnoreCase))
                            couplingMode = ParseCouplingMode(value);
                        else if (key.Equals("GasBuoyancyMode", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedGasMode))
                            gasMode = parsedGasMode;
                    }
                }

                int maxProc = 32;
                if (File.Exists("Max_Proc.txt"))
                {
                    string first = File.ReadLines("Max_Proc.txt").FirstOrDefault() ?? string.Empty;
                    if (!int.TryParse(StripInlineComment(first), NumberStyles.Integer, CultureInfo.InvariantCulture, out maxProc))
                        maxProc = 32;
                }
                maxProc = Math.Max(1, maxProc);

                bool reproducible = false;
                if (File.Exists("in.dat"))
                {
                    string[] lines = File.ReadAllLines("in.dat");
                    // ReadInDat consumes the fixed-seed flag from physical line 22.
                    if (lines.Length >= 22)
                    {
                        string token = FirstInputToken(lines[21]);
                        reproducible = int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fixedSeed) && fixedSeed == 1;
                    }
                }

                if (couplingMode == Program.DenseColumnCouplingModeKind.LegacyOnline &&
                    reproducible && maxProc > 1 && gasMode == 1)
                {
                    error = "Unsafe deterministic dense-gas configuration: DenseColumnCouplingMode=LegacyOnline with reproducible=1, Max_Proc>1, and GasBuoyancyMode=1 is order-dependent. Set DenseColumnCouplingMode=SynchronizedInstantaneous or Max_Proc=1.";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = "Dense-column startup preflight failed: " + ex.Message;
                return false;
            }
        }

        internal static Program.DenseColumnCouplingModeKind ParseCouplingMode(string value)
        {
            string normalized = StripInlineComment(value).Trim();
            if (normalized.Equals("LegacyOnline", StringComparison.OrdinalIgnoreCase))
                return Program.DenseColumnCouplingModeKind.LegacyOnline;
            if (normalized.Equals("SynchronizedInstantaneous", StringComparison.OrdinalIgnoreCase))
                return Program.DenseColumnCouplingModeKind.SynchronizedInstantaneous;
            throw new InvalidDataException($"DenseColumnCouplingMode must be LegacyOnline or SynchronizedInstantaneous, got '{normalized}'.");
        }

        internal static void ValidateEffectiveConfiguration()
        {
            if (!string.IsNullOrWhiteSpace(Program.DenseColumnConfigurationError))
                throw new InvalidDataException(Program.DenseColumnConfigurationError);

            if (Program.DenseColumnCouplingMode == Program.DenseColumnCouplingModeKind.LegacyOnline &&
                Program.UseFixedRndSeedVal && Program.pOptions.MaxDegreeOfParallelism > 1 &&
                Program.GasBuoyancyMode == 1)
            {
                throw new InvalidDataException(
                    "DenseColumnCouplingMode=LegacyOnline cannot be combined with reproducible=1, Max_Proc>1, and GasBuoyancyMode=1. Use SynchronizedInstantaneous or Max_Proc=1.");
            }

            double totalDuration = Program.TAUS * Math.Max(1, Program.MeteoTimeSer?.Count ?? 0);
            if (!double.IsFinite(totalDuration) || totalDuration <= 0.0)
                throw new InvalidDataException($"Total simulation duration must be finite and positive, got {totalDuration:G17} s.");
            Program.DenseColumnTotalSimulationSeconds = totalDuration;

            if (Program.DenseColumnCouplingMode == Program.DenseColumnCouplingModeKind.LegacyOnline)
            {
                Program.DenseColumnEffectiveTimeStepSeconds = 0.0;
                Program.DenseColumnCrossCoreDeterministic = false;
                return;
            }

            if (Program.ISTATIONAER != Consts.TransientMode)
                throw new InvalidDataException("SynchronizedInstantaneous requires transient GRAL mode.");
            if (Program.SnapshotSamplingMode != Program.SnapshotSamplingModeKind.ExactTime)
                throw new InvalidDataException("SynchronizedInstantaneous requires SnapshotSamplingMode=ExactTime.");
            if (!Program.ContinuousTraj)
                throw new InvalidDataException("SynchronizedInstantaneous requires ContinuousTraj=true.");
            if (!Program.UseFixedRndSeedVal)
                throw new InvalidDataException("SynchronizedInstantaneous requires reproducible=1 (fixed random seed in in.dat). ");
            if (Program.GasBuoyancyMode != 1)
                throw new InvalidDataException("SynchronizedInstantaneous v1 requires GasBuoyancyMode=1.");
            if (!Program.DenseColumnSmooth3x3)
                throw new InvalidDataException("SynchronizedInstantaneous v1 requires DenseColumnSmooth3x3=true.");
            if (!double.IsFinite(Program.ExactTimeMaxIntegrationStepSeconds) ||
                Program.ExactTimeMaxIntegrationStepSeconds <= 0.0 ||
                Program.ExactTimeMaxIntegrationStepSeconds > 0.5)
            {
                throw new InvalidDataException("ExactTimeMaxIntegrationStepSeconds must be finite and in (0, 0.5].");
            }

            Program.DenseColumnEffectiveTimeStepSeconds = Program.ExactTimeMaxIntegrationStepSeconds;
            Program.DenseColumnCrossCoreDeterministic = true;
        }

        internal static void LogEffectiveConfiguration(string status)
        {
            string effectiveStep = Program.DenseColumnCouplingMode == Program.DenseColumnCouplingModeKind.SynchronizedInstantaneous
                ? Program.DenseColumnEffectiveTimeStepSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s"
                : "legacy online";
            string info =
                $"DenseColumn status={status}; mode={Program.DenseColumnCouplingMode}; effective_step={effectiveStep}; " +
                $"total_simulation={Program.DenseColumnTotalSimulationSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s; " +
                $"averaging=ParticleCount; DenseColumnSmooth3x3={Program.DenseColumnSmooth3x3.ToString().ToLowerInvariant()}; " +
                $"logical_partitions={Program.DenseColumnLogicalPartitionCount}; Max_Proc={Program.pOptions.MaxDegreeOfParallelism}; " +
                $"cross_core_deterministic={Program.DenseColumnCrossCoreDeterministic.ToString().ToLowerInvariant()}; " +
                $"local_fallback_count={Interlocked.Read(ref Program.DenseColumnLocalFallbackCount)}";
            Console.WriteLine(info);
            ProgramWriters.LogfileGralCoreWrite(info);
        }

        internal static DenseColumnPhysicsInputs ResolvePhysicsInputs(
            in Program.DenseGasState state,
            in DenseColumnValue column,
            float rhoAir)
        {
            if (state.phase == Program.DensePhase.Neutral)
                return new DenseColumnPhysicsInputs(false, false, false, 0f, rhoAir, 0f, 0);

            float localH = MathF.Max(Program.DenseGroundEps, state.cloudDepth);
            float localRho = state.rhoBulk > 0f && float.IsFinite(state.rhoBulk) ? state.rhoBulk : rhoAir;
            float localExcess = MathF.Max(0f, (localRho - rhoAir) / MathF.Max(1e-6f, rhoAir));
            bool groundSpread = state.phase == Program.DensePhase.GroundSpread || state.hitGroundOnce;
            if (!groundSpread)
                return new DenseColumnPhysicsInputs(true, false, false, localH, localRho, localExcess, 0);

            if (column.HasData)
                return new DenseColumnPhysicsInputs(true, true, false, MathF.Max(Program.DenseGroundEps, column.H),
                    column.RhoBulk, column.BuoyancyExcess, column.ParticleCount);

            Interlocked.Increment(ref Program.DenseColumnLocalFallbackCount);
            return new DenseColumnPhysicsInputs(true, true, true, localH, localRho, localExcess, 0);
        }

        internal static double[] BuildGlobalBoundaries(
            double totalDurationSeconds,
            double synchronizationStepSeconds,
            IEnumerable<double> releaseTimes,
            IEnumerable<double> snapshotTimes,
            IEnumerable<double> meteorologicalBoundaries)
        {
            if (!double.IsFinite(totalDurationSeconds) || totalDurationSeconds <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(totalDurationSeconds));
            if (!double.IsFinite(synchronizationStepSeconds) || synchronizationStepSeconds <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(synchronizationStepSeconds));

            List<double> values = new List<double> { totalDurationSeconds };
            long layerCount = checked((long)Math.Ceiling(totalDurationSeconds / synchronizationStepSeconds));
            if (layerCount > 100_000_000L)
                throw new InvalidDataException($"Dense-column synchronization would require {layerCount} layers; refusing an unsafe allocation.");
            for (long layer = 1; layer <= layerCount; layer++)
                AddBoundary(values, Math.Min(totalDurationSeconds, layer * synchronizationStepSeconds), totalDurationSeconds);
            AddBoundaries(values, releaseTimes, totalDurationSeconds);
            AddBoundaries(values, snapshotTimes, totalDurationSeconds);
            AddBoundaries(values, meteorologicalBoundaries, totalDurationSeconds);

            values.Sort();
            List<double> unique = new List<double>(values.Count);
            foreach (double value in values)
            {
                if (unique.Count == 0 || Math.Abs(value - unique[unique.Count - 1]) > BoundaryTolerance)
                    unique.Add(value);
                else if (value > unique[unique.Count - 1])
                    unique[unique.Count - 1] = value;
            }
            return unique.ToArray();
        }

        private static void AddBoundaries(List<double> target, IEnumerable<double> source, double totalDuration)
        {
            if (source == null)
                return;
            foreach (double value in source)
                AddBoundary(target, value, totalDuration);
        }

        private static void AddBoundary(List<double> target, double value, double totalDuration)
        {
            if (!double.IsFinite(value))
                throw new InvalidDataException("A global synchronization boundary is NaN or Infinity.");
            if (value < -BoundaryTolerance || value > totalDuration + BoundaryTolerance)
                throw new InvalidDataException($"Synchronization boundary {value:G17} is outside [0,{totalDuration:G17}].");
            target.Add(Math.Clamp(value, 0.0, totalDuration));
        }

        private static IEnumerable<(string Key, string Value)> ReadKeyValueFile(string path)
        {
            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("!") || line.StartsWith("//"))
                    continue;
                int separator = line.IndexOf('=');
                if (separator <= 0)
                    continue;
                yield return (line.Substring(0, separator).Trim(), StripInlineComment(line.Substring(separator + 1)));
            }
        }

        private static string StripInlineComment(string value)
        {
            if (value == null)
                return string.Empty;
            int hash = value.IndexOf('#');
            int bang = value.IndexOf('!');
            int cut = hash < 0 ? bang : bang < 0 ? hash : Math.Min(hash, bang);
            return (cut >= 0 ? value.Substring(0, cut) : value).Trim();
        }

        private static string FirstInputToken(string value)
        {
            string stripped = StripInlineComment(value);
            string[] tokens = stripped.Split(new[] { ' ', ',', '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length == 0 ? string.Empty : tokens[0];
        }

        private static void RunSelfTest()
        {
            const float rhoAir = 1f;
            DenseColumnParticleSample[] samples =
            {
                new DenseColumnParticleSample(3, 2, 2, 1.0, 1f, 2f, 1.0, true, Program.DensePhase.Descent),
                new DenseColumnParticleSample(1, 2, 2, 1.0, 3f, 4f, 2.0, true, Program.DensePhase.GroundSpread),
                new DenseColumnParticleSample(2, 3, 2, 1.0, 9f, 6f, 100.0, true, Program.DensePhase.GroundSpread),
                new DenseColumnParticleSample(4, 2, 2, 2.0, 100f, 100f, 1.0, true, Program.DensePhase.Descent),
                new DenseColumnParticleSample(5, 2, 2, 1.0, 100f, 100f, 1.0, true, Program.DensePhase.Neutral)
            };

            DenseColumnSnapshot raw = DenseColumnSnapshot.Build(6, 6, 1.0, false, samples);
            DenseColumnValue rawCell = raw.Sample(2, 2, rhoAir);
            AssertEqual(2, rawCell.ParticleCount, "raw ParticleCount");
            AssertNear(2.0, rawCell.H, 1e-7, "raw H");
            AssertNear(3.0, rawCell.RhoBulk, 1e-7, "raw rhoBulk");

            DenseColumnSnapshot smooth = DenseColumnSnapshot.Build(6, 6, 1.0, true, samples);
            DenseColumnValue pooled = smooth.Sample(2, 2, rhoAir);
            AssertEqual(3, pooled.ParticleCount, "3x3 ParticleCount");
            AssertNear(13.0 / 3.0, pooled.H, 1e-6, "pooled 3x3 H");
            AssertNear(4.0, pooled.RhoBulk, 1e-7, "pooled 3x3 rhoBulk");
            AssertEqual(3, smooth.ContributingParticleCount, "causal active particle count");

            Program.DenseGasState state = Program.CreateInitialDenseGasState();
            state.cloudDepth = 2f;
            state.rhoBulk = 3f;
            state.phase = Program.DensePhase.Descent;
            DenseColumnPhysicsInputs descent = ResolvePhysicsInputs(state, pooled, rhoAir);
            if (descent.UsesCollectiveColumn || !descent.DenseFeedbackActive)
                throw new InvalidDataException("Descent phase incorrectly used collective horizontal spreading.");
            AssertNear(2.0, descent.H, 1e-7, "Descent local H");

            state.phase = Program.DensePhase.GroundSpread;
            DenseColumnPhysicsInputs spread = ResolvePhysicsInputs(state, pooled, rhoAir);
            if (!spread.UsesCollectiveColumn || spread.UsedLocalFallback)
                throw new InvalidDataException("GroundSpread phase did not use the collective column.");
            AssertNear(pooled.H, spread.H, 1e-7, "GroundSpread column H");

            state.phase = Program.DensePhase.Neutral;
            DenseColumnPhysicsInputs neutral = ResolvePhysicsInputs(state, pooled, rhoAir);
            if (neutral.DenseFeedbackActive)
                throw new InvalidDataException("Neutral phase retained dense-column feedback.");

            DenseColumnSnapshot beforeRelease = DenseColumnSnapshot.Build(6, 6, 0.999, true, samples);
            AssertEqual(0, beforeRelease.ContributingParticleCount, "future-state exclusion");

            double[] boundaries = BuildGlobalBoundaries(2.0, 0.5,
                new[] { 0.0, 1.0 }, new[] { 1.0, 2.0 }, new[] { 2.0 });
            double[] expected = { 0.0, 0.5, 1.0, 1.5, 2.0 };
            if (!boundaries.SequenceEqual(expected))
                throw new InvalidDataException("Global boundary union/order self-test failed.");

            foreach (int duration in new[] { 2, 300, 600, 1200 })
            {
                double[] oneSecondFrames = BuildGlobalBoundaries(duration, 1.0,
                    Array.Empty<double>(), Enumerable.Range(1, duration).Select(item => (double)item), Array.Empty<double>());
                AssertEqual(duration, oneSecondFrames.Length, $"{duration}s frame count");
                AssertNear(duration, oneSecondFrames[oneSecondFrames.Length - 1], 0.0, $"{duration}s final time");
            }

            KahanSum sum = default;
            sum.Add(1e16);
            sum.Add(1.0);
            sum.Add(-1e16);
            AssertNear(1.0, sum.Value, 0.0, "compensated sum");

            bool rejectedNonFinite = false;
            try { sum.Add(double.NaN); }
            catch (InvalidDataException) { rejectedNonFinite = true; }
            if (!rejectedNonFinite)
                throw new InvalidDataException("NaN accumulator gate did not fail.");
        }

        private static void AssertNear(double expected, double actual, double tolerance, string name)
        {
            if (!double.IsFinite(actual) || Math.Abs(expected - actual) > tolerance)
                throw new InvalidDataException($"{name}: expected {expected:G17}, got {actual:G17}.");
        }

        private static void AssertEqual(int expected, int actual, string name)
        {
            if (expected != actual)
                throw new InvalidDataException($"{name}: expected {expected}, got {actual}.");
        }
    }
}
