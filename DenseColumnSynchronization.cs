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
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GRAL_2001
{
    internal readonly struct ParticleStepSignal
    {
        internal readonly int ParticleId;
        internal readonly double TimeSeconds;
        internal readonly bool Active;
        internal readonly bool ReleaseBoundary;

        internal ParticleStepSignal(int particleId, double timeSeconds, bool active, bool releaseBoundary)
        {
            ParticleId = particleId;
            TimeSeconds = timeSeconds;
            Active = active;
            ReleaseBoundary = releaseBoundary;
        }
    }

    /// <summary>
    /// Persistent owner for the compiler-generated numerical coroutine.  All locals in
    /// Zeitschleife (including source momentum, Hurley state, reflection counters and RNG
    /// state) remain alive between MoveNext calls and therefore between global time layers.
    /// </summary>
    internal sealed class ParticleIntegrationState : IDisposable
    {
        private readonly IEnumerator<ParticleStepSignal> Enumerator;

        internal int ParticleId { get; }
        internal bool Initialized { get; private set; }
        internal bool Active { get; private set; }
        internal bool Completed { get; private set; }
        internal double TimeSeconds { get; private set; }

        internal ParticleIntegrationState(int particleId, IEnumerator<ParticleStepSignal> enumerator)
        {
            ParticleId = particleId;
            Enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
            Active = true;
        }

        internal bool MoveOneNumericalStep()
        {
            if (Completed)
                return false;
            if (!Enumerator.MoveNext())
            {
                Completed = true;
                Active = false;
                return false;
            }

            ParticleStepSignal signal = Enumerator.Current;
            if (signal.ParticleId != ParticleId)
                throw new InvalidDataException($"Particle state mismatch: owner={ParticleId}, signal={signal.ParticleId}.");
            if (Initialized && signal.TimeSeconds < TimeSeconds - 1e-10)
                throw new InvalidDataException($"Particle {ParticleId} clock moved backwards from {TimeSeconds:G17} to {signal.TimeSeconds:G17}.");
            Initialized = true;
            Active = signal.Active;
            TimeSeconds = signal.TimeSeconds;
            return true;
        }

        public void Dispose()
        {
            Enumerator.Dispose();
        }
    }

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
        internal readonly float MixtureHead;

        internal DenseColumnValue(float h, float rhoBulk, float buoyancyExcess, int particleCount, float mixtureHead = 0f)
        {
            H = h;
            RhoBulk = rhoBulk;
            BuoyancyExcess = buoyancyExcess;
            ParticleCount = particleCount;
            MixtureHead = mixtureHead;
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
        internal readonly float MixtureHead;

        internal DenseColumnPhysicsInputs(
            bool denseFeedbackActive,
            bool usesCollectiveColumn,
            bool usedLocalFallback,
            float h,
            float rhoBulk,
            float buoyancyExcess,
            int particleCount,
            float mixtureHead = 0f)
        {
            DenseFeedbackActive = denseFeedbackActive;
            UsesCollectiveColumn = usesCollectiveColumn;
            UsedLocalFallback = usedLocalFallback;
            H = h;
            RhoBulk = rhoBulk;
            BuoyancyExcess = buoyancyExcess;
            ParticleCount = particleCount;
            MixtureHead = mixtureHead;
        }
    }

    /// <summary>
    /// Immutable, double-buffer-friendly instantaneous column field.  Raw cells keep
    /// particle sums and counts; a 3x3 query pools those raw sums before dividing, so
    /// sparsely populated cells are never given the same weight as dense cells.
    /// </summary>
    internal sealed class DenseColumnSnapshot
    {
        internal struct Aggregate
        {
            internal KahanSum SumH;
            internal KahanSum SumRho;
            internal int Count;
            internal KahanSum GroundMass;
            internal KahanSum GroundHeightMoment;
            internal int GroundCount;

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
        private readonly int[] OccupiedCells;
        private readonly bool Smooth3x3;
        private readonly DenseColumnValue[] CachedSamples;
        private readonly float CachedAmbientDensity;

        // The driver joins all particle readers before building the next field.
        // Two buffers keep the field currently being sampled immutable.
        internal sealed class Storage
        {
            private Aggregate[] first;
            private Aggregate[] second;
            private DenseColumnValue[] firstSamples;
            private DenseColumnValue[] secondSamples;
            private bool useFirst;

            internal Aggregate[] Acquire(int length)
            {
                useFirst = !useFirst;
                ref Aggregate[] cells = ref (useFirst ? ref first : ref second);
                if (cells == null || cells.Length != length)
                    cells = new Aggregate[length];
                else
                    Array.Clear(cells);
                return cells;
            }

            internal DenseColumnValue[] AcquireSamples(int length)
            {
                ref DenseColumnValue[] samples = ref (useFirst ? ref firstSamples : ref secondSamples);
                if (samples == null || samples.Length != length)
                    samples = new DenseColumnValue[length];
                return samples;
            }
        }

        internal double PublishedTimeSeconds { get; }
        internal int ContributingParticleCount { get; }

        private DenseColumnSnapshot(
            int width,
            int height,
            double publishedTimeSeconds,
            bool smooth3x3,
            Aggregate[] cells,
            int contributingParticleCount,
            int[] occupiedCells,
            DenseColumnValue[] cachedSamples = null,
            float cachedAmbientDensity = 0f)
        {
            Width = width;
            Height = height;
            PublishedTimeSeconds = publishedTimeSeconds;
            Smooth3x3 = smooth3x3;
            Cells = cells;
            OccupiedCells = occupiedCells;
            ContributingParticleCount = contributingParticleCount;
            CachedSamples = cachedSamples;
            CachedAmbientDensity = cachedAmbientDensity;
            if (cachedSamples != null)
                foreach (int cellId in occupiedCells)
                    cachedSamples[cellId] = ComputeSample(cellId % width, cellId / width, cachedAmbientDensity);
        }

        internal static DenseColumnSnapshot Empty(int width, int height, double publishedTimeSeconds, bool smooth3x3)
        {
            ValidateDimensions(width, height);
            return new DenseColumnSnapshot(width, height, publishedTimeSeconds, smooth3x3,
                new Aggregate[checked(width * height)], 0, Array.Empty<int>());
        }

        internal static DenseColumnSnapshot Build(
            int width,
            int height,
            double publishedTimeSeconds,
            bool smooth3x3,
            IEnumerable<DenseColumnParticleSample> samples,
            bool ordered = false,
            Storage storage = null,
            float cacheAmbientDensity = 0f)
        {
            ValidateDimensions(width, height);
            if (!double.IsFinite(publishedTimeSeconds) || publishedTimeSeconds < 0.0)
                throw new ArgumentOutOfRangeException(nameof(publishedTimeSeconds));
            if (samples == null)
                throw new ArgumentNullException(nameof(samples));

            int length = checked(width * height);
            Aggregate[] cells = storage == null ? new Aggregate[length] : storage.Acquire(length);
            var occupied = new List<int>();
            int accepted = 0;
            int previousParticleId = 0;
            foreach (DenseColumnParticleSample sample in ordered ? samples : samples.OrderBy(item => item.ParticleId))
            {
                if (ordered && sample.ParticleId <= previousParticleId)
                    throw new InvalidDataException("Column samples must be in particle ID order.");
                previousParticleId = sample.ParticleId;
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
                if (cells[index].Count == 0)
                    occupied.Add(index);
                cells[index].Add(sample.HeightAboveTerrain, sample.RhoBulk);
                if (Program.UsesGroundMixtureInventory && sample.Phase == Program.DensePhase.GroundSpread &&
                    sample.HeightAboveTerrain <= Program.DZK_Trans[1])
                {
                    cells[index].GroundMass.Add(sample.Mass);
                    cells[index].GroundHeightMoment.Add(sample.Mass * sample.HeightAboveTerrain);
                    cells[index].GroundCount++;
                }
                checked { accepted++; }
            }

            occupied.Sort();
            return new DenseColumnSnapshot(width, height, publishedTimeSeconds, smooth3x3,
                cells, accepted, occupied.ToArray(), storage?.AcquireSamples(length), cacheAmbientDensity);
        }

        internal DenseColumnValue Sample(int cellX, int cellY, float rhoAir)
        {
            if (cellX < 0 || cellX >= Width || cellY < 0 || cellY >= Height)
                return new DenseColumnValue(0f, rhoAir, 0f, 0);
            if (!float.IsFinite(rhoAir) || rhoAir <= 0f)
                throw new ArgumentOutOfRangeException(nameof(rhoAir));

            int cellId = cellY * Width + cellX;
            if (CachedSamples != null && rhoAir == CachedAmbientDensity && Cells[cellId].Count > 0)
                return CachedSamples[cellId];

            return ComputeSample(cellX, cellY, rhoAir);
        }

        private DenseColumnValue ComputeSample(int cellX, int cellY, float rhoAir)
        {
            int xMin = Smooth3x3 ? Math.Max(0, cellX - 1) : cellX;
            int xMax = Smooth3x3 ? Math.Min(Width - 1, cellX + 1) : cellX;
            int yMin = Smooth3x3 ? Math.Max(0, cellY - 1) : cellY;
            int yMax = Smooth3x3 ? Math.Min(Height - 1, cellY + 1) : cellY;

            if (Program.DenseColumnBuoyancyFromMixtureMass)
                return SampleGroundMass(xMin, xMax, yMin, yMax, rhoAir);

            KahanSum sumH = default;
            KahanSum sumRho = default;
            int count = 0;
            for (int y = yMin; y <= yMax; y++)
            {
                for (int x = xMin; x <= xMax; x++)
                {
                    ref readonly Aggregate cell = ref Cells[y * Width + x];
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
            float mixtureHead = Program.DenseGravityHeadLimitedByMixtureMass
                ? SampleGroundMass(xMin, xMax, yMin, yMax, rhoAir).MixtureHead
                : 0f;
            return new DenseColumnValue(h, rho, excess, count, mixtureHead);
        }

        private DenseColumnValue SampleGroundMass(int xMin, int xMax, int yMin, int yMax, float rhoAir)
        {
            KahanSum mass = default;
            KahanSum heightMoment = default;
            int count = 0;
            for (int y = yMin; y <= yMax; y++)
            {
                for (int x = xMin; x <= xMax; x++)
                {
                    ref readonly Aggregate cell = ref Cells[y * Width + x];
                    if (cell.GroundCount == 0)
                        continue;
                    mass.Add(cell.GroundMass.Value);
                    heightMoment.Add(cell.GroundHeightMoment.Value);
                    count += cell.GroundCount;
                }
            }

            if (count == 0)
                return new DenseColumnValue(0f, rhoAir, 0f, 0);

            // B*H equals excess source-mixture volume per horizontal area.
            // The layer must have room for at least the undiluted mixture volume.
            double area = (double)Program.DXK * Program.DYK * (xMax - xMin + 1) * (yMax - yMin + 1);
            double sourceDensity = rhoAir * (double)Program.GasDensityRatio0;
            double tagDepth = mass.Value * Program.GridVolume * Program.TAUS * 1e-9 / (sourceDensity * area);
            double depth = Math.Max(Program.DenseGroundEps, Math.Max(tagDepth, 2.0 * heightMoment.Value / mass.Value));
            float excess = (float)(tagDepth / depth * (Program.GasDensityRatio0 - 1.0));
            return new DenseColumnValue((float)depth, rhoAir * (1f + excess), excess, count,
                (float)(tagDepth * (Program.GasDensityRatio0 - 1.0)));
        }

        internal IEnumerable<(int CellId, Aggregate Values)> EnumerateRawCells()
        {
            foreach (int cellId in OccupiedCells)
            {
                yield return (cellId, Cells[cellId]);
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

    internal enum DeterministicReductionField : byte
    {
        Deposition = 0,
        Conz3d = 1,
        Conz3dPlus = 2,
        Conz3dMinus = 3,
        Conz5d = 4,
        ConzSsum = 5,
        Receptor = 6,
        ReceptorMaximum = 7,
        Counter = 8,
        EmissionPerSourceGroup = 9,
        LogReflections = 10,
        LogTimesteps = 11
    }

    internal enum DeterministicCounter : byte
    {
        RemoveOutDomain,
        RemoveTop,
        RemoveGround,
        RemoveMassZero,
        RemoveOther,
        KeepEndOfStep,
        RemoveFFCell,
        RemoveTunnel,
        RemoveMaxLoops,
        KeepGround,
        DenseColumnLocalFallback
    }

    internal readonly struct DeterministicReductionKey : IComparable<DeterministicReductionKey>
    {
        internal readonly DeterministicReductionField Field;
        internal readonly int A;
        internal readonly int B;
        internal readonly int C;
        internal readonly int D;

        internal DeterministicReductionKey(DeterministicReductionField field, int a, int b = 0, int c = 0, int d = 0)
        {
            Field = field;
            A = a;
            B = b;
            C = c;
            D = d;
        }

        public int CompareTo(DeterministicReductionKey other)
        {
            int compare = Field.CompareTo(other.Field);
            if (compare != 0) return compare;
            compare = A.CompareTo(other.A); if (compare != 0) return compare;
            compare = B.CompareTo(other.B); if (compare != 0) return compare;
            compare = C.CompareTo(other.C); if (compare != 0) return compare;
            return D.CompareTo(other.D);
        }

        public override bool Equals(object obj)
        {
            return obj is DeterministicReductionKey other && CompareTo(other) == 0;
        }

        public override int GetHashCode()
        {
            return HashCode.Combine((byte)Field, A, B, C, D);
        }
    }

    internal sealed class DeterministicPartitionAccumulator
    {
        internal readonly Dictionary<DeterministicReductionKey, KahanSum> Sums =
            new Dictionary<DeterministicReductionKey, KahanSum>();
        internal readonly Dictionary<DeterministicReductionKey, double> Maxima =
            new Dictionary<DeterministicReductionKey, double>();

        internal void Add(DeterministicReductionKey key, double value)
        {
            if (!double.IsFinite(value))
                throw new InvalidDataException($"Deterministic reduction {key.Field} received NaN or Infinity.");
            Sums.TryGetValue(key, out KahanSum sum);
            sum.Add(value);
            Sums[key] = sum;
        }

        internal void Maximum(DeterministicReductionKey key, double value)
        {
            if (!double.IsFinite(value))
                throw new InvalidDataException($"Deterministic maximum {key.Field} received NaN or Infinity.");
            if (!Maxima.TryGetValue(key, out double oldValue) || value > oldValue)
                Maxima[key] = value;
        }
    }

    internal static class DenseColumnDeterministicReduction
    {
        [ThreadStatic]
        private static DeterministicPartitionAccumulator Current;

        internal static void Enter(DeterministicPartitionAccumulator accumulator)
        {
            if (Current != null)
                throw new InvalidOperationException("A deterministic partition accumulator is already active on this worker.");
            Current = accumulator ?? throw new ArgumentNullException(nameof(accumulator));
        }

        internal static void Exit()
        {
            Current = null;
        }

        internal static bool TryAddDeposition(int i, int j, int sourceGroup, double value) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.Deposition, i, j, sourceGroup), value);

        internal static bool TryAddConz3d(int i, int j, int slice, int sourceGroup, double value) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.Conz3d, i, j, slice, sourceGroup), value);

        internal static bool TryAddConz3dPlus(int i, int j, int slice, int sourceGroup, double value) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.Conz3dPlus, i, j, slice, sourceGroup), value);

        internal static bool TryAddConz3dMinus(int i, int j, int slice, int sourceGroup, double value) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.Conz3dMinus, i, j, slice, sourceGroup), value);

        internal static bool TryAddConz5d(int i, int j, int k, int sourceGroup, double value) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.Conz5d, i, j, k, sourceGroup), value);

        internal static bool TryAddConzSsum(int i, int j, int k, double value) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.ConzSsum, i, j, k), value);

        internal static bool TryAddReceptor(int receptor, int sourceGroup, double value) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.Receptor, receptor, sourceGroup), value);

        internal static bool TryAddEmissionPerSourceGroup(int sourceGroup, double value) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.EmissionPerSourceGroup, sourceGroup), value);

        internal static bool TryIncrementLogReflections(int bucket) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.LogReflections, bucket), 1.0);

        internal static bool TryIncrementLogTimesteps(int bucket) =>
            TryAdd(new DeterministicReductionKey(DeterministicReductionField.LogTimesteps, bucket), 1.0);

        internal static bool TryMaximumReceptor(int receptor, int sourceGroup, double value)
        {
            if (Current == null)
                return false;
            Current.Maximum(new DeterministicReductionKey(DeterministicReductionField.ReceptorMaximum, receptor, sourceGroup), value);
            return true;
        }

        internal static void IncrementCounter(DeterministicCounter counter, ref int legacyCounter)
        {
            if (!TryAdd(new DeterministicReductionKey(DeterministicReductionField.Counter, (int)counter), 1.0))
                Interlocked.Increment(ref legacyCounter);
        }

        internal static void IncrementDenseColumnLocalFallback()
        {
            if (!TryAdd(new DeterministicReductionKey(
                DeterministicReductionField.Counter,
                (int)DeterministicCounter.DenseColumnLocalFallback), 1.0))
            {
                Interlocked.Increment(ref Program.DenseColumnLocalFallbackCount);
            }
        }

        private static bool TryAdd(DeterministicReductionKey key, double value)
        {
            if (Current == null)
                return false;
            Current.Add(key, value);
            return true;
        }

        internal static void MergeFixedOrder(
            IReadOnlyList<DeterministicPartitionAccumulator> partitions,
            Dictionary<DeterministicReductionKey, KahanSum> windowSums,
            Dictionary<DeterministicReductionKey, double> windowMaxima)
        {
            for (int partition = 0; partition < partitions.Count; partition++)
            {
                DeterministicPartitionAccumulator accumulator = partitions[partition];
                foreach (KeyValuePair<DeterministicReductionKey, KahanSum> item in accumulator.Sums.OrderBy(item => item.Key))
                {
                    windowSums.TryGetValue(item.Key, out KahanSum sum);
                    sum.Add(item.Value.Value);
                    windowSums[item.Key] = sum;
                }
                foreach (KeyValuePair<DeterministicReductionKey, double> item in accumulator.Maxima.OrderBy(item => item.Key))
                {
                    if (!windowMaxima.TryGetValue(item.Key, out double oldValue) || item.Value > oldValue)
                        windowMaxima[item.Key] = item.Value;
                }
            }
        }

        internal static void Materialize(
            Dictionary<DeterministicReductionKey, KahanSum> sums,
            Dictionary<DeterministicReductionKey, double> maxima)
        {
            foreach (KeyValuePair<DeterministicReductionKey, KahanSum> item in sums.OrderBy(item => item.Key))
            {
                DeterministicReductionKey key = item.Key;
                double value = item.Value.Value;
                switch (key.Field)
                {
                    case DeterministicReductionField.Deposition:
                        Program.Depo_conz[key.A][key.B][key.C] += value;
                        break;
                    case DeterministicReductionField.Conz3d:
                        Program.Conz3d[key.A][key.B][key.C][key.D] += CheckedFloat(value, key.Field);
                        break;
                    case DeterministicReductionField.Conz3dPlus:
                        Program.Conz3dp[key.A][key.B][key.C][key.D] += CheckedFloat(value, key.Field);
                        break;
                    case DeterministicReductionField.Conz3dMinus:
                        Program.Conz3dm[key.A][key.B][key.C][key.D] += CheckedFloat(value, key.Field);
                        break;
                    case DeterministicReductionField.Conz5d:
                        TransientPresets.GetWritableCell(Program.Conz5d, key.A, key.B, key.C)[key.D] += CheckedFloat(value, key.Field);
                        break;
                    case DeterministicReductionField.ConzSsum:
                        Program.ConzSsum[key.A][key.B][key.C] += CheckedFloat(value, key.Field);
                        break;
                    case DeterministicReductionField.Receptor:
                        Program.ReceptorConc[key.A][key.B] += value;
                        break;
                    case DeterministicReductionField.EmissionPerSourceGroup:
                        Program.EmissionPerSG[key.A] += value;
                        break;
                    case DeterministicReductionField.LogReflections:
                        Program.LogReflexions[key.A] += checked((int)Math.Round(value));
                        break;
                    case DeterministicReductionField.LogTimesteps:
                        Program.Log_Timesteps[key.A] += checked((int)Math.Round(value));
                        break;
                    case DeterministicReductionField.Counter:
                        AddCounter((DeterministicCounter)key.A, checked((int)Math.Round(value)));
                        break;
                    default:
                        throw new InvalidOperationException($"Unsupported deterministic sum field {key.Field}.");
                }
            }

            foreach (KeyValuePair<DeterministicReductionKey, double> item in maxima.OrderBy(item => item.Key))
            {
                if (item.Key.Field != DeterministicReductionField.ReceptorMaximum)
                    throw new InvalidOperationException($"Unsupported deterministic maximum field {item.Key.Field}.");
                Program.ReceptorParticleMaxConc[item.Key.A][item.Key.B] =
                    Math.Max(Program.ReceptorParticleMaxConc[item.Key.A][item.Key.B], item.Value);
            }
        }

        private static float CheckedFloat(double value, DeterministicReductionField field)
        {
            float result = (float)value;
            if (!float.IsFinite(result))
                throw new InvalidDataException($"Deterministic reduction {field} overflows float output storage.");
            return result;
        }

        private static void AddCounter(DeterministicCounter counter, int value)
        {
            switch (counter)
            {
                case DeterministicCounter.RemoveOutDomain: Program.Remove_OutDomain += value; break;
                case DeterministicCounter.RemoveTop: Program.Remove_Top += value; break;
                case DeterministicCounter.RemoveGround: Program.Remove_Ground += value; break;
                case DeterministicCounter.RemoveMassZero: Program.Remove_MassZero += value; break;
                case DeterministicCounter.RemoveOther: Program.Remove_Other += value; break;
                case DeterministicCounter.KeepEndOfStep: Program.Keep_EndOfStep += value; break;
                case DeterministicCounter.RemoveFFCell: Program.Remove_FFCell += value; break;
                case DeterministicCounter.RemoveTunnel: Program.Remove_Tunnel += value; break;
                case DeterministicCounter.RemoveMaxLoops: Program.Remove_MaxLoops += value; break;
                case DeterministicCounter.KeepGround: Program.Keep_Ground += value; break;
                case DeterministicCounter.DenseColumnLocalFallback: Program.DenseColumnLocalFallbackCount += value; break;
                default: throw new InvalidOperationException($"Unknown deterministic counter {counter}.");
            }
        }
    }

    internal static class DenseColumnRuntime
    {
        private const double BoundaryTolerance = 1e-10;
        private static readonly object DriverLock = new object();
        private static ParticleIntegrationState[] ParticleStates = Array.Empty<ParticleIntegrationState>();
        private static DenseColumnSnapshot PublishedSnapshot;
        private static double[] GlobalBoundaries = Array.Empty<double>();
        private static int NextBoundaryIndex;
        private static readonly List<DeterminismLayerRecord> DeterminismLayers = new List<DeterminismLayerRecord>();
        private static readonly Dictionary<DeterministicReductionKey, KahanSum> WindowSums =
            new Dictionary<DeterministicReductionKey, KahanSum>();
        private static readonly Dictionary<DeterministicReductionKey, double> WindowMaxima =
            new Dictionary<DeterministicReductionKey, double>();
        private static bool DriverInitialized;
        private static bool DriverCompleted;
        private static LayerParticlePhysicsDiagnostics[] LayerPhysicsDiagnostics =
            Array.Empty<LayerParticlePhysicsDiagnostics>();
        private static long PreviousLayerFallbackCount;

        private struct LayerParticlePhysicsDiagnostics
        {
            internal bool HasInternalStep;
            internal double MinimumInternalStep;
            internal double MaximumUgPhysical;
            internal long CflLimitedCount;
            internal long LeeSampleCount;
            internal double LeeFactorMinimum;
            internal double LeeFactorMaximum;
            internal KahanSum LeeFactorSum;
            internal double RiStarMinimum;
            internal double RiStarMaximumFinite;
            internal bool RiStarHasFinite;
            internal bool RiStarHasInfinity;
        }

        private readonly struct LayerPhysicsSummary
        {
            internal LayerPhysicsSummary(
                double? minimumInternalStep,
                double? maximumUgPhysical,
                long cflLimitedCount,
                double? leeFactorMinimum,
                double? leeFactorMean,
                double? leeFactorMaximum,
                double? riStarMinimum,
                double? riStarMaximumFinite,
                bool riStarHasInfinity)
            {
                MinimumInternalStep = minimumInternalStep;
                MaximumUgPhysical = maximumUgPhysical;
                CflLimitedCount = cflLimitedCount;
                LeeFactorMinimum = leeFactorMinimum;
                LeeFactorMean = leeFactorMean;
                LeeFactorMaximum = leeFactorMaximum;
                RiStarMinimum = riStarMinimum;
                RiStarMaximumFinite = riStarMaximumFinite;
                RiStarHasInfinity = riStarHasInfinity;
            }

            internal double? MinimumInternalStep { get; }
            internal double? MaximumUgPhysical { get; }
            internal long CflLimitedCount { get; }
            internal double? LeeFactorMinimum { get; }
            internal double? LeeFactorMean { get; }
            internal double? LeeFactorMaximum { get; }
            internal double? RiStarMinimum { get; }
            internal double? RiStarMaximumFinite { get; }
            internal bool RiStarHasInfinity { get; }
        }

        private sealed class DeterminismLayerRecord
        {
            public double time_s { get; set; }
            public string particle_state_sha256 { get; set; } = string.Empty;
            public string dense_column_sha256 { get; set; } = string.Empty;
            public string receptor_frame_sha256 { get; set; } = string.Empty;
            public int active_particles { get; set; }
            public int dense_column_particles { get; set; }
            public long local_fallback_count { get; set; }
            public long local_fallback_count_layer { get; set; }
            public double? minimum_internal_step_s { get; set; }
            public double? ug_phys_max_m_s { get; set; }
            public long cfl_limited_count { get; set; }
            public double? lee_wind_factor_min { get; set; }
            public double? lee_wind_factor_mean { get; set; }
            public double? lee_wind_factor_max { get; set; }
            public double? lee_ri_star_min { get; set; }
            public double? lee_ri_star_max_finite { get; set; }
            public bool lee_ri_star_contains_infinity { get; set; }
        }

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

            if (Program.DenseVerticalSuppressionOnVariance &&
                (Program.DenseColumnCouplingMode != Program.DenseColumnCouplingModeKind.SynchronizedInstantaneous ||
                 Program.GasBuoyancyMode != 1 || !Program.UseDenseTurbulenceSuppression || Program.Topo != Consts.TerrainFlat))
                throw new InvalidDataException("DenseVerticalSuppressionOnVariance requires flat terrain and synchronized heavy-gas turbulence suppression.");
            if (Program.DenseMaterialAffineSlumping &&
                (Program.DenseColumnCouplingMode != Program.DenseColumnCouplingModeKind.SynchronizedInstantaneous ||
                 Program.DenseGravityNumericsMode != Program.DenseGravityNumericsModeKind.AdaptiveCfl ||
                 Program.GasBuoyancyMode != 1 || !Program.UseDenseVolumeSourceFootprint ||
                 Program.UseDenseVolumeSourceAdvectionScaling))
                throw new InvalidDataException("DenseMaterialAffineSlumping requires a synchronized heavy-gas run with adaptive CFL and unscaled volume footprints.");
            if (Program.UsesGroundMixtureInventory &&
                (Program.DenseColumnCouplingMode != Program.DenseColumnCouplingModeKind.SynchronizedInstantaneous ||
                 Program.DenseGravityNumericsMode != Program.DenseGravityNumericsModeKind.AdaptiveCfl ||
                 Program.GasBuoyancyMode != 1 || Program.Topo != Consts.TerrainFlat ||
                 !(Program.GasDensityRatio0 > 1f) || !float.IsFinite(Program.GasDensityRatio0)))
                throw new InvalidDataException("Mixture-mass ground inventory requires synchronized flat-ground heavy gas with adaptive CFL and a density ratio above one.");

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

        internal static DenseColumnValue SamplePublishedColumn(int cellX, int cellY, float rhoAir)
        {
            DenseColumnSnapshot snapshot = Volatile.Read(ref PublishedSnapshot);
            return snapshot == null
                ? new DenseColumnValue(0f, rhoAir, 0f, 0)
                : snapshot.Sample(cellX, cellY, rhoAir);
        }

        internal static void AdvanceSynchronizedWindow(int inclusiveLowerBound, int exclusiveUpperBound)
        {
            if (Program.DenseColumnCouplingMode != Program.DenseColumnCouplingModeKind.SynchronizedInstantaneous)
                throw new InvalidOperationException("The synchronized particle driver was called in LegacyOnline mode.");
            if (inclusiveLowerBound != 1 || exclusiveUpperBound != Program.NTEILMAX + 1)
                throw new InvalidOperationException(
                    $"SynchronizedInstantaneous requires the complete fixed particle range [1,{Program.NTEILMAX + 1}), got [{inclusiveLowerBound},{exclusiveUpperBound}).");

            lock (DriverLock)
            {
                EnsureSynchronizedDriverInitialized();
                double completedMeteorologicalTime = Math.Min(
                    Program.DenseColumnTotalSimulationSeconds,
                    (Program.IWET - Program.SnapshotIWETBase + 1.0) * Program.TAUS);

                while (NextBoundaryIndex < GlobalBoundaries.Length &&
                    GlobalBoundaries[NextBoundaryIndex] <= completedMeteorologicalTime + BoundaryTolerance)
                {
                    ProcessSynchronizedBoundary(GlobalBoundaries[NextBoundaryIndex]);
                    NextBoundaryIndex++;
                }

                RecordTransientConcentrationAtWindowEnd(completedMeteorologicalTime);
                bool reachedFinalBoundary = NextBoundaryIndex == GlobalBoundaries.Length;
                if (reachedFinalBoundary && !DriverCompleted)
                {
                    FinalizeParticleStates();
                    DriverCompleted = true;
                }
                DenseColumnDeterministicReduction.Materialize(WindowSums, WindowMaxima);
                WindowSums.Clear();
                WindowMaxima.Clear();
                WriteDeterminismManifest(completed: DriverCompleted, aborted: false, error: null);
            }
        }

        internal static void AbortSynchronizedDriver(Exception error)
        {
            lock (DriverLock)
            {
                if (!DriverInitialized)
                    return;
                DenseExactTimeReceptors.Abort();
                WriteDeterminismManifest(completed: false, aborted: true, error: error?.GetBaseException().Message);
            }
        }

        private static void EnsureSynchronizedDriverInitialized()
        {
            if (DriverInitialized)
                return;
            if (Program.NTEILMAX < 1)
                throw new InvalidOperationException("SynchronizedInstantaneous has no numerical particles.");
            if (Program.ParticleReleaseTimeSeconds == null || Program.ParticleReleaseTimeSeconds.Length <= Program.NTEILMAX)
                throw new InvalidOperationException("ExactTime particle release clocks are unavailable.");

            ParticleStates = new ParticleIntegrationState[Program.NTEILMAX + 1];
            LayerPhysicsDiagnostics = new LayerParticlePhysicsDiagnostics[Program.NTEILMAX + 1];
            PreviousLayerFallbackCount = CurrentDenseColumnLocalFallbackCount();
            DenseExactTimeReceptors.Initialize(Program.NTEILMAX);
            PublishedSnapshot = DenseColumnSnapshot.Empty(Math.Max(2, Program.NII + 2), Math.Max(2, Program.NJJ + 2),
                0.0, Program.DenseColumnSmooth3x3);
            Volatile.Write(ref PublishedSnapshot, PublishedSnapshot);

            double[] releases = Enumerable.Range(1, Program.NTEILMAX)
                .Where(id => Program.ParticleSource[id] != 0 && double.IsFinite(Program.ParticleReleaseTimeSeconds[id]))
                .Select(id => Program.ParticleReleaseTimeSeconds[id])
                .ToArray();
            double[] snapshots = EnumerateSnapshotTimes().ToArray();
            int meteoWindows = Math.Max(1, Program.MeteoTimeSer?.Count ?? 0);
            double[] meteorologicalBoundaries = Enumerable.Range(1, meteoWindows)
                .Select(window => Math.Min(Program.DenseColumnTotalSimulationSeconds, window * (double)Program.TAUS))
                .ToArray();
            GlobalBoundaries = BuildGlobalBoundaries(
                Program.DenseColumnTotalSimulationSeconds,
                Program.ExactTimeMaxIntegrationStepSeconds,
                releases,
                snapshots,
                meteorologicalBoundaries);
            NextBoundaryIndex = 0;
            DeterminismLayers.Clear();
            DriverCompleted = false;
            DriverInitialized = true;

            string info = $"Synchronized particle driver initialized: particles={Program.NTEILMAX}, boundaries={GlobalBoundaries.Length}, logical_partitions={Program.DenseColumnLogicalPartitionCount}.";
            Console.WriteLine(info);
            ProgramWriters.LogfileGralCoreWrite(info);
        }

        private static void ProcessSynchronizedBoundary(double targetTime)
        {
            Program.DenseColumnSynchronizedTargetTimeSeconds = targetTime;

            // 1. Advance particles that existed immediately before this boundary.
            RunFixedPartitions(particleId =>
            {
                ParticleIntegrationState state = ParticleStates[particleId];
                if (state != null && state.Initialized && state.Active && state.TimeSeconds < targetTime - BoundaryTolerance)
                    AdvanceParticleTo(state, targetTime);
            });

            // 2. Apply all release events at this exact time, in fixed partition/ID order.
            RunFixedPartitions(particleId =>
            {
                if (ParticleStates[particleId] != null || Program.ParticleSource[particleId] == 0)
                    return;
                double release = Program.ParticleReleaseTimeSeconds[particleId];
                if (Math.Abs(release - targetTime) > BoundaryTolerance)
                    return;

                ParticleIntegrationState state = Zeitschleife.InitializeParticleState(particleId);
                ParticleStates[particleId] = state;
                if (!state.MoveOneNumericalStep())
                    throw new InvalidOperationException($"Particle {particleId} failed during InitializeParticleState().");
                AssertParticleAtTarget(state, targetTime);
            });

            // 3. Build and atomically publish the immutable instantaneous column.
            DenseColumnSnapshot nextSnapshot = BuildSnapshotFromCurrentParticles(targetTime);
            Volatile.Write(ref PublishedSnapshot, nextSnapshot);

            // 4. Record this time's immutable snapshot after release and column publication.
            string receptorFrameHash = string.Empty;
            if (IsSnapshotTime(targetTime))
            {
                if (Program.Enable3DSnapshots)
                {
                    RecordDeterministicSnapshot(targetTime);
                    ExactTimeSnapshotManager.FlushFramesThrough(targetTime);
                }
                if (Program.DenseReceptorSamplingMode ==
                    Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime)
                    receptorFrameHash = RecordParticlePuffFrame(targetTime);
            }

            DeterminismLayers.Add(BuildDeterminismLayer(targetTime, nextSnapshot, receptorFrameHash));
        }

        private static void AdvanceParticleTo(ParticleIntegrationState state, double targetTime)
        {
            while (state.Active && !state.Completed && state.TimeSeconds < targetTime - BoundaryTolerance)
            {
                if (!state.MoveOneNumericalStep())
                    break;
            }
            if (state.Active)
                AssertParticleAtTarget(state, targetTime);
        }

        /// <summary>
        /// Records observation-only layer diagnostics in a particle-owned slot.
        /// The values are never read by a physics path and therefore cannot alter
        /// trajectory or random-number state.
        /// </summary>
        internal static void RecordNumericalStepDiagnostics(
            int particleId,
            float internalTimeStep,
            float ugPhysical,
            float leeWindFactor,
            float leeRiStar,
            bool cflLimited)
        {
            if (!DriverInitialized || particleId <= 0 || particleId >= LayerPhysicsDiagnostics.Length)
                return;
            if (!float.IsFinite(internalTimeStep) || internalTimeStep <= 0f ||
                !float.IsFinite(ugPhysical) || ugPhysical < 0f)
                throw new InvalidDataException(
                    $"Invalid dense-gas layer diagnostic for particle {particleId}: dt={internalTimeStep}, UgPhys={ugPhysical}.");

            ref LayerParticlePhysicsDiagnostics diagnostics = ref LayerPhysicsDiagnostics[particleId];
            if (!diagnostics.HasInternalStep)
            {
                diagnostics.HasInternalStep = true;
                diagnostics.MinimumInternalStep = internalTimeStep;
                diagnostics.MaximumUgPhysical = ugPhysical;
            }
            else
            {
                diagnostics.MinimumInternalStep = Math.Min(diagnostics.MinimumInternalStep, internalTimeStep);
                diagnostics.MaximumUgPhysical = Math.Max(diagnostics.MaximumUgPhysical, ugPhysical);
            }
            if (cflLimited)
                diagnostics.CflLimitedCount = checked(diagnostics.CflLimitedCount + 1);

            if (Program.DenseMeanAdvectionMode != Program.DenseMeanAdvectionModeKind.Lee2007Inertia)
                return;
            if (!float.IsFinite(leeWindFactor) || leeWindFactor < 0f || leeWindFactor > 1f ||
                !float.IsFinite(leeRiStar) || leeRiStar < 0f)
                throw new InvalidDataException(
                    $"Invalid Lee diagnostic for particle {particleId}: factor={leeWindFactor}, Ri*={leeRiStar}.");
            if (diagnostics.LeeSampleCount == 0)
            {
                diagnostics.LeeFactorMinimum = leeWindFactor;
                diagnostics.LeeFactorMaximum = leeWindFactor;
            }
            else
            {
                diagnostics.LeeFactorMinimum = Math.Min(diagnostics.LeeFactorMinimum, leeWindFactor);
                diagnostics.LeeFactorMaximum = Math.Max(diagnostics.LeeFactorMaximum, leeWindFactor);
            }
            if (leeRiStar == float.MaxValue)
                diagnostics.RiStarHasInfinity = true;
            else if (!diagnostics.RiStarHasFinite)
            {
                diagnostics.RiStarMinimum = leeRiStar;
                diagnostics.RiStarMaximumFinite = leeRiStar;
                diagnostics.RiStarHasFinite = true;
            }
            else
            {
                diagnostics.RiStarMinimum = Math.Min(diagnostics.RiStarMinimum, leeRiStar);
                diagnostics.RiStarMaximumFinite = Math.Max(diagnostics.RiStarMaximumFinite, leeRiStar);
            }
            diagnostics.LeeFactorSum.Add(leeWindFactor);
            diagnostics.LeeSampleCount = checked(diagnostics.LeeSampleCount + 1);
        }

        private static void AssertParticleAtTarget(ParticleIntegrationState state, double targetTime)
        {
            if (Math.Abs(state.TimeSeconds - targetTime) > Math.Max(BoundaryTolerance, Math.Abs(targetTime) * 1e-10))
                throw new InvalidOperationException(
                    $"Particle {state.ParticleId} did not stop on the global boundary: clock={state.TimeSeconds:G17}, target={targetTime:G17}.");
        }

        private static void RunFixedPartitions(Action<int> action)
        {
            DeterministicPartitionAccumulator[] accumulators = new DeterministicPartitionAccumulator[Program.DenseColumnLogicalPartitionCount];
            for (int partition = 0; partition < accumulators.Length; partition++)
                accumulators[partition] = new DeterministicPartitionAccumulator();

            Parallel.For(0, Program.DenseColumnLogicalPartitionCount, Program.pOptions, partition =>
            {
                DenseColumnDeterministicReduction.Enter(accumulators[partition]);
                try
                {
                    for (int particleId = partition + 1; particleId <= Program.NTEILMAX;
                        particleId += Program.DenseColumnLogicalPartitionCount)
                    {
                        action(particleId);
                    }
                }
                finally
                {
                    DenseColumnDeterministicReduction.Exit();
                }
            });
            DenseColumnDeterministicReduction.MergeFixedOrder(accumulators, WindowSums, WindowMaxima);
        }

        private static void RecordTransientConcentrationAtWindowEnd(double timeSeconds)
        {
            RunFixedPartitions(particleId =>
            {
                ParticleIntegrationState owner = ParticleStates[particleId];
                if (owner == null || !owner.Active || owner.Completed ||
                    Program.ParticleMode[particleId] >= Consts.DepoOnly ||
                    Math.Abs(owner.TimeSeconds - timeSeconds) > BoundaryTolerance)
                    return;

                double x = Program.Xcoord[particleId];
                double y = Program.YCoord[particleId];
                int cellX = (int)((x - Program.IKOOAGRAL) / Program.DXK) + 1;
                int cellY = (int)((y - Program.JKOOAGRAL) / Program.DYK) + 1;
                if (cellX < 1 || cellX > Program.NII || cellY < 1 || cellY > Program.NJJ)
                    return;
                float terrain = Program.Topo == Consts.TerrainAvailable ? Program.AHK[cellX][cellY] : 0f;
                int sourceGroup = Program.SourceGroups.IndexOf(Program.ParticleSG[particleId]);
                if (sourceGroup < 0)
                    return;
                TransientConcentration.Conz5dZeitschleife(
                    Consts.ParticleNotReflected,
                    Program.ZCoord[particleId],
                    terrain,
                    Program.ParticleMass[particleId],
                    Program.DXK * Program.DYK,
                    0f,
                    x - Program.IKOOAGRAL,
                    y - Program.JKOOAGRAL,
                    sourceGroup);
            });
        }

        private static DenseColumnSnapshot BuildSnapshotFromCurrentParticles(double targetTime)
        {
            ColumnSamples.Clear();
            for (int particleId = 1; particleId <= Program.NTEILMAX; particleId++)
            {
                ParticleIntegrationState owner = ParticleStates[particleId];
                if (owner == null || !owner.Initialized || !owner.Active || owner.Completed)
                    continue;
                if (Math.Abs(owner.TimeSeconds - targetTime) > BoundaryTolerance)
                    throw new InvalidOperationException($"Active particle {particleId} is not synchronized at t={targetTime:G17}.");

                double x = Program.Xcoord[particleId];
                double y = Program.YCoord[particleId];
                int cellX = (int)((x - Program.IKOOAGRAL) / Program.DXK) + 1;
                int cellY = (int)((y - Program.JKOOAGRAL) / Program.DYK) + 1;
                bool inDomain = cellX >= 1 && cellX <= Program.NII && cellY >= 1 && cellY <= Program.NJJ;
                float terrain = inDomain && Program.Topo == Consts.TerrainAvailable
                    ? Program.AHK[cellX][cellY]
                    : 0f;
                Program.DenseGasState denseState = Program.DenseStates[particleId];
                ColumnSamples.Add(new DenseColumnParticleSample(
                    particleId,
                    cellX,
                    cellY,
                    owner.TimeSeconds,
                    Program.ZCoord[particleId] - terrain,
                    denseState.rhoBulk,
                    Program.ParticleMass[particleId],
                    inDomain && Program.ParticleSource[particleId] != 0,
                    denseState.phase));
            }

            return DenseColumnSnapshot.Build(
                Math.Max(2, Program.NII + 2),
                Math.Max(2, Program.NJJ + 2),
                targetTime,
                Program.DenseColumnSmooth3x3,
                ColumnSamples, ordered: true, storage: ColumnStorage, cacheAmbientDensity: Zeitschleife.DenseRhoAir());
        }

        private static readonly List<DenseColumnParticleSample> ColumnSamples = new();
        private static readonly DenseColumnSnapshot.Storage ColumnStorage = new();

        private static IEnumerable<double> EnumerateSnapshotTimes()
        {
            if (!double.IsFinite(Program.SnapshotStartSeconds) ||
                !double.IsFinite(Program.SnapshotEndSeconds) ||
                !double.IsFinite(Program.SnapshotIntervalSeconds) ||
                Program.SnapshotIntervalSeconds <= 0.0)
                yield break;

            long count = checked((long)Math.Floor(
                (Program.SnapshotEndSeconds - Program.SnapshotStartSeconds) /
                Program.SnapshotIntervalSeconds + 1e-9) + 1L);
            for (long frame = 0; frame < count; frame++)
                yield return Program.SnapshotStartSeconds + frame * Program.SnapshotIntervalSeconds;
        }

        private static bool IsSnapshotTime(double timeSeconds)
        {
            if (timeSeconds < Program.SnapshotStartSeconds - BoundaryTolerance ||
                timeSeconds > Program.SnapshotEndSeconds + BoundaryTolerance)
                return false;
            double frame = (timeSeconds - Program.SnapshotStartSeconds) / Program.SnapshotIntervalSeconds;
            return Math.Abs(frame - Math.Round(frame)) <= 1e-9;
        }

        private static void RecordDeterministicSnapshot(double sampleTime)
        {
            List<ExactTimeParticleRecord> records = new List<ExactTimeParticleRecord>();
            for (int particleId = 1; particleId <= Program.NTEILMAX; particleId++)
            {
                ParticleIntegrationState owner = ParticleStates[particleId];
                if (owner == null || !owner.Active || owner.Completed || Program.ParticleMode[particleId] >= Consts.DepoOnly)
                    continue;
                double x = Program.Xcoord[particleId];
                double y = Program.YCoord[particleId];
                int cellX = (int)((x - Program.IKOOAGRAL) / Program.DXK) + 1;
                int cellY = (int)((y - Program.JKOOAGRAL) / Program.DYK) + 1;
                float terrain = cellX >= 1 && cellX <= Program.NII && cellY >= 1 && cellY <= Program.NJJ && Program.Topo == Consts.TerrainAvailable
                    ? Program.AHK[cellX][cellY]
                    : 0f;
                records.Add(new ExactTimeParticleRecord(
                    particleId,
                    Program.ZCoord[particleId],
                    terrain,
                    Program.ParticleMass[particleId],
                    x - Program.IKOOAGRAL,
                    y - Program.JKOOAGRAL));
            }
            ExactTimeSnapshotManager.RecordDeterministicFrame(sampleTime, records);
        }

        private static string RecordParticlePuffFrame(double sampleTime)
        {
            List<DenseExactTimeReceptors.ParticlePuffSample> samples =
                new List<DenseExactTimeReceptors.ParticlePuffSample>();
            for (int particleId = 1; particleId <= Program.NTEILMAX; particleId++)
            {
                ParticleIntegrationState owner = ParticleStates[particleId];
                if (owner == null || !owner.Active || owner.Completed ||
                    Program.ParticleMode[particleId] >= Consts.DepoOnly ||
                    !(Program.ParticleMass[particleId] > 0.0))
                    continue;

                double x = Program.Xcoord[particleId];
                double y = Program.YCoord[particleId];
                int cellX = (int)((x - Program.IKOOAGRAL) / Program.DXK) + 1;
                int cellY = (int)((y - Program.JKOOAGRAL) / Program.DYK) + 1;
                bool inDomain = cellX >= 1 && cellX <= Program.NII &&
                    cellY >= 1 && cellY <= Program.NJJ;
                if (!inDomain)
                    continue;
                float terrain = Program.Topo == Consts.TerrainAvailable
                    ? Program.AHK[cellX][cellY]
                    : 0f;
                samples.Add(DenseExactTimeReceptors.CreateSample(
                    particleId,
                    Program.ParticleSG[particleId],
                    Program.ParticleMass[particleId],
                    x,
                    y,
                    Program.ZCoord[particleId] - terrain));
            }
            return DenseExactTimeReceptors.RecordFrame(sampleTime, samples);
        }

        private static DeterminismLayerRecord BuildDeterminismLayer(
            double timeSeconds,
            DenseColumnSnapshot snapshot,
            string receptorFrameHash)
        {
            LayerPhysicsSummary physicsSummary = ConsumeLayerPhysicsDiagnostics();
            int active = 0;
            using IncrementalHash particleHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] particleRecord = DeterminismHashBuffer;
            int particleBytes = 0;
            for (int particleId = 1; particleId <= Program.NTEILMAX; particleId++)
            {
                ParticleIntegrationState owner = ParticleStates[particleId];
                bool isActive = owner != null && owner.Active && !owner.Completed;
                if (isActive) active++;
                int offset = particleBytes;
                WriteInt32(particleRecord, ref offset, particleId);
                WriteByte(particleRecord, ref offset, isActive ? (byte)1 : (byte)0);
                WriteInt32(particleRecord, ref offset, Program.ParticleSource[particleId]);
                WriteDouble(particleRecord, ref offset, Program.Xcoord[particleId]);
                WriteDouble(particleRecord, ref offset, Program.YCoord[particleId]);
                WriteSingle(particleRecord, ref offset, Program.ZCoord[particleId]);
                WriteDouble(particleRecord, ref offset, Program.ParticleMass[particleId]);
                WriteDouble(particleRecord, ref offset, Program.ParticleClockSeconds[particleId]);
                bool hasTurbulenceState = Program.ParticleTurbInitialized != null &&
                    particleId < Program.ParticleTurbInitialized.Length;
                WriteByte(particleRecord, ref offset, hasTurbulenceState ? (byte)1 : (byte)0);
                if (hasTurbulenceState)
                {
                    WriteByte(particleRecord, ref offset, Program.ParticleTurbInitialized[particleId] ? (byte)1 : (byte)0);
                    WriteSingle(particleRecord, ref offset, Program.ParticleVelX[particleId]);
                    WriteSingle(particleRecord, ref offset, Program.ParticleVelY[particleId]);
                    WriteSingle(particleRecord, ref offset, Program.ParticleVelZ[particleId]);
                    WriteUInt32(particleRecord, ref offset, Program.ParticleRngW[particleId]);
                    WriteUInt32(particleRecord, ref offset, Program.ParticleRngZ[particleId]);
                    WriteSingle(particleRecord, ref offset, Program.ParticleAgeSeconds[particleId]);
                }
                bool hasDenseState = Program.DenseStates != null && particleId < Program.DenseStates.Length;
                WriteByte(particleRecord, ref offset, hasDenseState ? (byte)1 : (byte)0);
                if (hasDenseState)
                    WriteDenseStateRecord(particleRecord, ref offset, Program.DenseStates[particleId]);
                particleBytes = offset;
                if (particleBytes > particleRecord.Length - 256)
                {
                    particleHash.AppendData(particleRecord.AsSpan(0, particleBytes));
                    particleBytes = 0;
                }
            }
            if (particleBytes > 0)
                particleHash.AppendData(particleRecord.AsSpan(0, particleBytes));

            using IncrementalHash columnHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach ((int cellId, DenseColumnSnapshot.Aggregate cell) in snapshot.EnumerateRawCells())
            {
                AppendInt32(columnHash, cellId);
                AppendDouble(columnHash, cell.SumH.Value);
                AppendDouble(columnHash, cell.SumRho.Value);
                AppendInt32(columnHash, cell.Count);
                if (Program.UsesGroundMixtureInventory)
                {
                    AppendDouble(columnHash, cell.GroundMass.Value);
                    AppendDouble(columnHash, cell.GroundHeightMoment.Value);
                    AppendInt32(columnHash, cell.GroundCount);
                }
            }

            long fallbackCount = CurrentDenseColumnLocalFallbackCount();
            long fallbackCountLayer = checked(fallbackCount - PreviousLayerFallbackCount);
            PreviousLayerFallbackCount = fallbackCount;
            return new DeterminismLayerRecord
            {
                time_s = timeSeconds,
                particle_state_sha256 = Convert.ToHexString(particleHash.GetHashAndReset()).ToLowerInvariant(),
                dense_column_sha256 = Convert.ToHexString(columnHash.GetHashAndReset()).ToLowerInvariant(),
                receptor_frame_sha256 = receptorFrameHash ?? string.Empty,
                active_particles = active,
                dense_column_particles = snapshot.ContributingParticleCount,
                local_fallback_count = fallbackCount,
                local_fallback_count_layer = fallbackCountLayer,
                minimum_internal_step_s = physicsSummary.MinimumInternalStep,
                ug_phys_max_m_s = physicsSummary.MaximumUgPhysical,
                cfl_limited_count = physicsSummary.CflLimitedCount,
                lee_wind_factor_min = physicsSummary.LeeFactorMinimum,
                lee_wind_factor_mean = physicsSummary.LeeFactorMean,
                lee_wind_factor_max = physicsSummary.LeeFactorMaximum,
                lee_ri_star_min = physicsSummary.RiStarMinimum,
                lee_ri_star_max_finite = physicsSummary.RiStarMaximumFinite,
                lee_ri_star_contains_infinity = physicsSummary.RiStarHasInfinity
            };
        }

        private static readonly byte[] DeterminismHashBuffer = new byte[64 * 1024];

        private static LayerPhysicsSummary ConsumeLayerPhysicsDiagnostics()
        {
            bool hasInternalStep = false;
            double minimumInternalStep = double.PositiveInfinity;
            double maximumUgPhysical = 0.0;
            long cflLimitedCount = 0;
            long leeSampleCount = 0;
            double leeFactorMinimum = double.PositiveInfinity;
            double leeFactorMaximum = double.NegativeInfinity;
            KahanSum leeFactorSum = default;
            double riStarMinimum = double.PositiveInfinity;
            double riStarMaximumFinite = double.NegativeInfinity;
            bool riStarHasFinite = false;
            bool riStarHasInfinity = false;

            for (int particleId = 1; particleId < LayerPhysicsDiagnostics.Length; particleId++)
            {
                LayerParticlePhysicsDiagnostics diagnostics = LayerPhysicsDiagnostics[particleId];
                LayerPhysicsDiagnostics[particleId] = default;
                if (!diagnostics.HasInternalStep)
                    continue;
                hasInternalStep = true;
                minimumInternalStep = Math.Min(minimumInternalStep, diagnostics.MinimumInternalStep);
                maximumUgPhysical = Math.Max(maximumUgPhysical, diagnostics.MaximumUgPhysical);
                cflLimitedCount = checked(cflLimitedCount + diagnostics.CflLimitedCount);
                if (diagnostics.LeeSampleCount == 0)
                    continue;

                leeSampleCount = checked(leeSampleCount + diagnostics.LeeSampleCount);
                leeFactorMinimum = Math.Min(leeFactorMinimum, diagnostics.LeeFactorMinimum);
                leeFactorMaximum = Math.Max(leeFactorMaximum, diagnostics.LeeFactorMaximum);
                leeFactorSum.Add(diagnostics.LeeFactorSum.Value);
                riStarHasInfinity |= diagnostics.RiStarHasInfinity;
                if (diagnostics.RiStarHasFinite)
                {
                    riStarMinimum = Math.Min(riStarMinimum, diagnostics.RiStarMinimum);
                    riStarMaximumFinite = Math.Max(riStarMaximumFinite, diagnostics.RiStarMaximumFinite);
                    riStarHasFinite = true;
                }
            }

            return new LayerPhysicsSummary(
                hasInternalStep ? minimumInternalStep : null,
                hasInternalStep ? maximumUgPhysical : null,
                cflLimitedCount,
                leeSampleCount > 0 ? leeFactorMinimum : null,
                leeSampleCount > 0 ? leeFactorSum.Value / leeSampleCount : null,
                leeSampleCount > 0 ? leeFactorMaximum : null,
                riStarHasFinite ? riStarMinimum : null,
                riStarHasFinite ? riStarMaximumFinite : null,
                riStarHasInfinity);
        }

        private static long CurrentDenseColumnLocalFallbackCount()
        {
            long materialized = Interlocked.Read(ref Program.DenseColumnLocalFallbackCount);
            DeterministicReductionKey key = new DeterministicReductionKey(
                DeterministicReductionField.Counter,
                (int)DeterministicCounter.DenseColumnLocalFallback);
            if (!WindowSums.TryGetValue(key, out KahanSum pending))
                return materialized;
            return checked(materialized + (long)Math.Round(pending.Value));
        }

        private static void WriteDenseStateRecord(Span<byte> buffer, ref int offset, Program.DenseGasState state)
        {
            WriteSingle(buffer, ref offset, state.rhoBulk); WriteSingle(buffer, ref offset, state.cloudDepth);
            WriteSingle(buffer, ref offset, state.halfWidthX); WriteSingle(buffer, ref offset, state.halfWidthY);
            WriteSingle(buffer, ref offset, state.up); WriteSingle(buffer, ref offset, state.vp); WriteSingle(buffer, ref offset, state.wp);
            WriteByte(buffer, ref offset, (byte)state.phase); WriteSingle(buffer, ref offset, state.spreadAngle); WriteSingle(buffer, ref offset, state.Ug);
            WriteByte(buffer, ref offset, state.spreadActive ? (byte)1 : (byte)0);
            WriteByte(buffer, ref offset, state.hitGroundOnce ? (byte)1 : (byte)0);
            WriteSingle(buffer, ref offset, state.lastRelax);
            WriteSingle(buffer, ref offset, state.denseAge); WriteSingle(buffer, ref offset, state.groundSpreadAge);
            WriteSingle(buffer, ref offset, state.passiveCandidateAge); WriteSingle(buffer, ref offset, state.passiveDecayAge);
            WriteByte(buffer, ref offset, state.passiveDecayActive ? (byte)1 : (byte)0);
            WriteSingle(buffer, ref offset, state.spreadDirX); WriteSingle(buffer, ref offset, state.spreadDirY);
            WriteSingle(buffer, ref offset, state.HbulkLocal); WriteSingle(buffer, ref offset, state.RhoBulkLocal);
            WriteSingle(buffer, ref offset, state.BbulkLocal); WriteInt32(buffer, ref offset, state.ColumnCount);
            if (Program.DenseMaterialAffineSlumping)
                WriteSingle(buffer, ref offset, state.slumpingRadiusFraction);
            if (Program.DenseGravityHeadLimitedByMixtureMass)
                WriteSingle(buffer, ref offset, state.mixtureGravityHead);
        }

        private static void WriteByte(Span<byte> buffer, ref int offset, byte value)
        {
            buffer[offset++] = value;
        }

        private static void WriteInt32(Span<byte> buffer, ref int offset, int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.Slice(offset, 4), value);
            offset += 4;
        }

        private static void WriteUInt32(Span<byte> buffer, ref int offset, uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(offset, 4), value);
            offset += 4;
        }

        private static void WriteSingle(Span<byte> buffer, ref int offset, float value)
        {
            WriteInt32(buffer, ref offset, BitConverter.SingleToInt32Bits(value));
        }

        private static void WriteDouble(Span<byte> buffer, ref int offset, double value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buffer.Slice(offset, 8), BitConverter.DoubleToInt64Bits(value));
            offset += 8;
        }

        private static void AppendInt32(IncrementalHash hash, int value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
            hash.AppendData(buffer);
        }

        private static void AppendDouble(IncrementalHash hash, double value)
        {
            Span<byte> buffer = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(buffer, BitConverter.DoubleToInt64Bits(value));
            hash.AppendData(buffer);
        }

        private static void FinalizeParticleStates()
        {
            Program.DenseColumnSynchronizedTargetTimeSeconds = Program.DenseColumnTotalSimulationSeconds;
            RunFixedPartitions(particleId =>
            {
                ParticleIntegrationState state = ParticleStates[particleId];
                if (state == null)
                    return;
                if (!state.Completed)
                    state.MoveOneNumericalStep();
                state.Dispose();
            });
            DenseExactTimeReceptors.Complete();
        }

        private static void WriteDeterminismManifest(bool completed, bool aborted, string error)
        {
            object manifest = new
            {
                format = "GRAL DenseColumn Determinism Manifest",
                format_version = 2,
                dense_column_coupling_mode = Program.DenseColumnCouplingMode.ToString(),
                synchronization_step_s = Program.DenseColumnEffectiveTimeStepSeconds,
                total_simulation_s = Program.DenseColumnTotalSimulationSeconds,
                averaging = "ParticleCount",
                dense_column_smooth_3x3 = Program.DenseColumnSmooth3x3,
                dense_mean_advection_mode = Program.DenseMeanAdvectionMode.ToString(),
                dense_inertia_coefficient = Program.DenseInertiaCoefficient,
                dense_gravity_numerics_mode = Program.DenseGravityNumericsMode.ToString(),
                dense_gravity_cfl = Program.DenseGravityCfl,
                dense_ug_abort_limit_m_s = Program.DenseUgAbortLimit,
                dense_spread_factor = Program.DenseSpreadFactor,
                dense_receptor_sampling_mode = Program.DenseReceptorSamplingMode.ToString(),
                receptor_exact_time_output = Program.DenseReceptorSamplingMode ==
                    Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime
                    ? DenseExactTimeReceptors.OutputFileName
                    : null,
                logical_partitions = Program.DenseColumnLogicalPartitionCount,
                max_proc = Program.pOptions.MaxDegreeOfParallelism,
                cross_core_deterministic = Program.DenseColumnCrossCoreDeterministic,
                completed,
                aborted,
                error,
                layers = DeterminismLayers
            };
            string path = Path.Combine(Environment.CurrentDirectory, "determinism_manifest.json");
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
            File.Move(temporary, path, true);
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
                $"mean_advection={Program.DenseMeanAdvectionMode}; CI={Program.DenseInertiaCoefficient.ToString("G9", CultureInfo.InvariantCulture)}; " +
                $"gravity_numerics={Program.DenseGravityNumericsMode}; CFL={Program.DenseGravityCfl.ToString("G9", CultureInfo.InvariantCulture)}; " +
                $"Ug_abort={Program.DenseUgAbortLimit.ToString("G9", CultureInfo.InvariantCulture)} m/s; " +
                $"receptor_sampling={Program.DenseReceptorSamplingMode}; " +
                $"logical_partitions={Program.DenseColumnLogicalPartitionCount}; Max_Proc={Program.pOptions.MaxDegreeOfParallelism}; " +
                $"cross_core_deterministic={Program.DenseColumnCrossCoreDeterministic.ToString().ToLowerInvariant()}; " +
                $"local_fallback_count={Interlocked.Read(ref Program.DenseColumnLocalFallbackCount)}";
            Console.WriteLine(info);
            ProgramWriters.LogfileGralCoreWrite(info);

            string fingerprintPath = Path.Combine(Environment.CurrentDirectory, "gral_build_fingerprint.txt");
            File.AppendAllLines(fingerprintPath, new[]
            {
                $"DenseColumn[{status}].CouplingMode={Program.DenseColumnCouplingMode}",
                $"DenseColumn[{status}].EffectiveTimeStepSeconds={Program.DenseColumnEffectiveTimeStepSeconds.ToString("G17", CultureInfo.InvariantCulture)}",
                $"DenseColumn[{status}].TotalSimulationSeconds={Program.DenseColumnTotalSimulationSeconds.ToString("G17", CultureInfo.InvariantCulture)}",
                $"DenseColumn[{status}].Averaging=ParticleCount",
                $"DenseColumn[{status}].Smooth3x3={Program.DenseColumnSmooth3x3.ToString().ToLowerInvariant()}",
                $"DenseColumn[{status}].MeanAdvectionMode={Program.DenseMeanAdvectionMode}",
                $"DenseColumn[{status}].InertiaCoefficient={Program.DenseInertiaCoefficient.ToString("G9", CultureInfo.InvariantCulture)}",
                $"DenseColumn[{status}].GravityNumericsMode={Program.DenseGravityNumericsMode}",
                $"DenseColumn[{status}].GravityCfl={Program.DenseGravityCfl.ToString("G9", CultureInfo.InvariantCulture)}",
                $"DenseColumn[{status}].UgAbortLimit={Program.DenseUgAbortLimit.ToString("G9", CultureInfo.InvariantCulture)}",
                $"DenseColumn[{status}].ReceptorSamplingMode={Program.DenseReceptorSamplingMode}",
                $"DenseColumn[{status}].LogicalPartitions={Program.DenseColumnLogicalPartitionCount}",
                $"DenseColumn[{status}].MaxProc={Program.pOptions.MaxDegreeOfParallelism}",
                $"DenseColumn[{status}].CrossCoreDeterministic={Program.DenseColumnCrossCoreDeterministic.ToString().ToLowerInvariant()}",
                $"DenseColumn[{status}].LocalFallbackCount={Interlocked.Read(ref Program.DenseColumnLocalFallbackCount)}"
            });
        }

        internal static DenseColumnPhysicsInputs ResolvePhysicsInputs(
            in Program.DenseGasState state,
            in DenseColumnValue column,
            float rhoAir,
            float heightAboveTerrain = 0f)
        {
            if (state.phase == Program.DensePhase.Neutral)
                return new DenseColumnPhysicsInputs(false, false, false, 0f, rhoAir, 0f, 0);

            float localH = MathF.Max(Program.DenseGroundEps, state.cloudDepth);
            float localRho = state.rhoBulk > 0f && float.IsFinite(state.rhoBulk) ? state.rhoBulk : rhoAir;
            float localExcess = MathF.Max(0f, (localRho - rhoAir) / MathF.Max(1e-6f, rhoAir));
            bool groundSpread = state.phase == Program.DensePhase.GroundSpread || state.hitGroundOnce;
            if (!groundSpread)
                return new DenseColumnPhysicsInputs(true, false, false, localH, localRho, localExcess, 0);

            if (Program.DenseColumnBuoyancyFromMixtureMass && (!column.HasData || heightAboveTerrain > Program.DZK_Trans[1]))
                return new DenseColumnPhysicsInputs(false, false, false, 0f, rhoAir, 0f, 0);

            if (column.HasData)
                return new DenseColumnPhysicsInputs(true, true, false, MathF.Max(Program.DenseGroundEps, column.H),
                    column.RhoBulk, column.BuoyancyExcess, column.ParticleCount,
                    heightAboveTerrain <= Program.DZK_Trans[1] ? column.MixtureHead : 0f);

            DenseColumnDeterministicReduction.IncrementDenseColumnLocalFallback();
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

        private static void TestMixtureMassColumn()
        {
            bool savedMode = Program.DenseColumnBuoyancyFromMixtureMass;
            bool savedLimit = Program.DenseGravityHeadLimitedByMixtureMass;
            float savedRatio = Program.GasDensityRatio0;
            var savedDx = Program.DXK;
            var savedDy = Program.DYK;
            var savedVolume = Program.GridVolume;
            var savedTaus = Program.TAUS;
            float savedThickness = Program.DZK_Trans[1];
            try
            {
                Program.DenseColumnBuoyancyFromMixtureMass = true;
                Program.GasDensityRatio0 = 2f;
                Program.DXK = 2f;
                Program.DYK = 2f;
                Program.DZK_Trans[1] = 2f;
                Program.GridVolume = 1;
                Program.TAUS = 1;
                var samples = new[]
                {
                    new DenseColumnParticleSample(1, 2, 2, 1, .25f, 2f, 8e9, true, Program.DensePhase.GroundSpread),
                    new DenseColumnParticleSample(2, 2, 2, 1, 3f, 2f, 80e9, true, Program.DensePhase.GroundSpread),
                    new DenseColumnParticleSample(3, 2, 2, 1, .25f, 2f, 80e9, true, Program.DensePhase.Descent)
                };
                DenseColumnValue column = DenseColumnSnapshot.Build(4, 4, 1, false, samples).Sample(2, 2, 1f);
                AssertEqual(1, column.ParticleCount, "ground-layer mass membership");
                AssertNear(1.0, column.H, 1e-7, "source volume depth");
                AssertNear(1.0, column.H * column.BuoyancyExcess, 1e-7, "mass-derived column buoyancy head");
                var state = new Program.DenseGasState { phase = Program.DensePhase.GroundSpread };
                if (ResolvePhysicsInputs(state, column, 1f, 3f).DenseFeedbackActive)
                    throw new InvalidDataException("Ground-layer pressure acted on a lofted particle.");

                Program.DenseGravityHeadLimitedByMixtureMass = true;
                float limitedSpeed = DenseGasLee2007.ComputeGravitySpreadSpeed(1f, 1f, 2f, column.MixtureHead);
                AssertNear(Math.Sqrt(2.0 * 9.81), limitedSpeed, 5e-7, "ground-inventory gravity-speed limit");
            }
            finally
            {
                Program.DenseColumnBuoyancyFromMixtureMass = savedMode;
                Program.DenseGravityHeadLimitedByMixtureMass = savedLimit;
                Program.GasDensityRatio0 = savedRatio;
                Program.DXK = savedDx;
                Program.DYK = savedDy;
                Program.DZK_Trans[1] = savedThickness;
                Program.GridVolume = savedVolume;
                Program.TAUS = savedTaus;
            }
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

            DenseColumnSnapshot cached = DenseColumnSnapshot.Build(6, 6, 1.0, true, samples,
                storage: new DenseColumnSnapshot.Storage(), cacheAmbientDensity: rhoAir);
            DenseColumnValue cachedCell = cached.Sample(2, 2, rhoAir);
            AssertNear(pooled.H, cachedCell.H, 0, "cached height");
            AssertNear(pooled.BuoyancyExcess, cachedCell.BuoyancyExcess, 0, "cached density contrast");
            AssertEqual(pooled.ParticleCount, cachedCell.ParticleCount, "cached sample count");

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

            Program.DenseColumnCouplingModeKind savedCouplingMode = Program.DenseColumnCouplingMode;
            int savedGasBuoyancyMode = Program.GasBuoyancyMode;
            try
            {
                Program.DenseColumnCouplingMode = Program.DenseColumnCouplingModeKind.SynchronizedInstantaneous;
                Program.GasBuoyancyMode = 1;
                state.spreadActive = true;
                state.passiveDecayActive = true;
                state.up = 4f;
                state.vp = 5f;
                state.wp = 6f;
                state.Ug = 7f;
                float ux = 1f;
                float uy = 2f;
                float uz = 3f;
                Zeitschleife.ApplyDenseLightBuoyancy(ref ux, ref uy, ref uz, ref state,
                    0.5f, 1f, 0f, 0.25f);
                AssertNear(1.0, ux, 0.0, "Neutral kernel ux");
                AssertNear(2.0, uy, 0.0, "Neutral kernel uy");
                AssertNear(3.0, uz, 0.0, "Neutral kernel uz");
                AssertNear(0.0, state.up, 0.0, "Neutral kernel up");
                AssertNear(0.0, state.vp, 0.0, "Neutral kernel vp");
                AssertNear(0.0, state.wp, 0.0, "Neutral kernel wp");
                AssertNear(0.0, state.Ug, 0.0, "Neutral kernel Ug");
                if (state.spreadActive || state.passiveDecayActive)
                    throw new InvalidDataException("Neutral kernel retained a dense-gas activity flag.");
            }
            finally
            {
                Program.DenseColumnCouplingMode = savedCouplingMode;
                Program.GasBuoyancyMode = savedGasBuoyancyMode;
            }

            DenseColumnSnapshot beforeRelease = DenseColumnSnapshot.Build(6, 6, 0.999, true, samples);
            AssertEqual(0, beforeRelease.ContributingParticleCount, "future-state exclusion");

            TestMixtureMassColumn();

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

            RunLayerPhysicsDiagnosticsSelfTest();
        }

        private static void RunLayerPhysicsDiagnosticsSelfTest()
        {
            bool savedDriverInitialized = DriverInitialized;
            LayerParticlePhysicsDiagnostics[] savedDiagnostics = LayerPhysicsDiagnostics;
            Program.DenseMeanAdvectionModeKind savedMode = Program.DenseMeanAdvectionMode;
            try
            {
                DriverInitialized = true;
                LayerPhysicsDiagnostics = new LayerParticlePhysicsDiagnostics[4];
                Program.DenseMeanAdvectionMode = Program.DenseMeanAdvectionModeKind.Lee2007Inertia;
                RecordNumericalStepDiagnostics(1, 0.25f, 2f, 0.7f, float.MaxValue, true);
                RecordNumericalStepDiagnostics(1, 0.125f, 3f, 0.8f, 4f, false);
                RecordNumericalStepDiagnostics(2, 0.5f, 1f, 1f, 0f, true);
                LayerPhysicsSummary summary = ConsumeLayerPhysicsDiagnostics();
                AssertNear(0.125, summary.MinimumInternalStep.Value, 0.0, "layer minimum internal step");
                AssertNear(3.0, summary.MaximumUgPhysical.Value, 0.0, "layer maximum UgPhys");
                AssertEqual(2, checked((int)summary.CflLimitedCount), "layer CFL limit count");
                AssertNear(0.7, summary.LeeFactorMinimum.Value, 1e-7, "layer Lee factor minimum");
                AssertNear((0.7 + 0.8 + 1.0) / 3.0, summary.LeeFactorMean.Value, 1e-7,
                    "layer Lee factor mean");
                AssertNear(1.0, summary.LeeFactorMaximum.Value, 0.0, "layer Lee factor maximum");
                AssertNear(0.0, summary.RiStarMinimum.Value, 0.0, "layer Ri minimum");
                AssertNear(4.0, summary.RiStarMaximumFinite.Value, 0.0, "layer Ri finite maximum");
                if (!summary.RiStarHasInfinity)
                    throw new InvalidDataException("Layer Ri infinity marker was lost.");

                LayerPhysicsSummary empty = ConsumeLayerPhysicsDiagnostics();
                if (empty.MinimumInternalStep.HasValue || empty.MaximumUgPhysical.HasValue ||
                    empty.LeeFactorMean.HasValue || empty.CflLimitedCount != 0)
                    throw new InvalidDataException("Layer diagnostics were not reset after publication.");
            }
            finally
            {
                DriverInitialized = savedDriverInitialized;
                LayerPhysicsDiagnostics = savedDiagnostics;
                Program.DenseMeanAdvectionMode = savedMode;
            }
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
