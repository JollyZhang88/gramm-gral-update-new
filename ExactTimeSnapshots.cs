#region Copyright
///<remarks>
/// <Graz Lagrangian Particle Dispersion Model>
/// Copyright (C) [2019]  [Dietmar Oettl, Markus Kuntner]
/// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License.
///</remarks>
#endregion

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace GRAL_2001
{
    internal readonly struct ExactTimeParticleRecord
    {
        internal readonly int ParticleId;
        internal readonly float ZCoordinate;
        internal readonly float TerrainHeight;
        internal readonly double NormalizedParticleMass;
        internal readonly double Xsi;
        internal readonly double Eta;

        internal ExactTimeParticleRecord(
            int particleId,
            float zCoordinate,
            float terrainHeight,
            double normalizedParticleMass,
            double xsi,
            double eta)
        {
            ParticleId = particleId;
            ZCoordinate = zCoordinate;
            TerrainHeight = terrainHeight;
            NormalizedParticleMass = normalizedParticleMass;
            Xsi = xsi;
            Eta = eta;
        }
    }

    internal static class ExactTimeSnapshotManager
    {
        private static readonly object StateLock = new object();
        private static ExactTimeSnapshotSeries ActiveSeries;

        internal static bool IsActive => ActiveSeries != null;

        internal static void Start()
        {
            lock (StateLock)
            {
                if (ActiveSeries != null)
                    throw new InvalidOperationException("ExactTime snapshot manager is already active.");
                ActiveSeries = new ExactTimeSnapshotSeries();
                CoordinateBoxObservations.Start();
            }
        }

        internal static void RecordParticle(
            double sampleTimeSeconds,
            float zCoordinate,
            float terrainHeight,
            double normalizedParticleMass,
            double xsi,
            double eta)
        {
            ExactTimeSnapshotSeries series = ActiveSeries;
            if (series == null)
                return;
            series.RecordParticle(sampleTimeSeconds, zCoordinate, terrainHeight, normalizedParticleMass, xsi, eta);
        }

        internal static void RecordDeterministicFrame(
            double sampleTimeSeconds,
            IReadOnlyList<ExactTimeParticleRecord> orderedParticles)
        {
            ActiveSeries?.RecordDeterministicFrame(sampleTimeSeconds, orderedParticles);
        }

        internal static void FlushThreadBuffers()
        {
            ActiveSeries?.FlushThreadBuffers();
        }

        internal static void FlushFramesThrough(double completedSimulationTimeSeconds)
        {
            ActiveSeries?.FlushFramesThrough(completedSimulationTimeSeconds);
            CoordinateBoxObservations.Flush(completedSimulationTimeSeconds, exclusive: false);
        }

        internal static void CompleteAndWait()
        {
            ExactTimeSnapshotSeries series;
            lock (StateLock)
            {
                series = ActiveSeries;
                ActiveSeries = null;
            }
            series?.CompleteAndWait();
            CoordinateBoxObservations.Complete(completed: true);
        }

        internal static void Abort()
        {
            ExactTimeSnapshotSeries series;
            lock (StateLock)
            {
                series = ActiveSeries;
                ActiveSeries = null;
            }
            series?.Abort();
            CoordinateBoxObservations.Complete(completed: false);
        }
    }

    internal sealed class ExactTimeSnapshotSeries
    {
        private const int TileEdge = 8;
        private const int TileValueCount = TileEdge * TileEdge * TileEdge;
        private const int ThreadBufferLimit = 4096;
        private const int SparseTileInitialCapacity = 4;
        private const int SparseTileDenseThreshold = 48;
        private const long EstimatedTileBaseBytes = 224;
        private const long EstimatedArrayHeaderBytes = 48;
        private const long EstimatedContributionBytes = 56;

        private readonly SnapshotGeometry Geometry;
        private readonly string OutputDirectory;
        private readonly string FramesDirectory;
        private readonly int FrameCount;
        private readonly int TileCountY;
        private readonly int TileCountZ;
        private readonly long MemoryLimitBytes;
        private readonly long ThreadBufferReserveBytes;
        private readonly ConcurrentDictionary<int, FrameAccumulator> Frames = new ConcurrentDictionary<int, FrameAccumulator>();
        private readonly ConcurrentDictionary<int, FrameMassAccumulator> FrameMasses = new ConcurrentDictionary<int, FrameMassAccumulator>();
        private readonly ThreadLocal<SnapshotThreadBuffer> ThreadBuffers;
        private readonly Channel<SnapshotFramePayload> WriterChannel;
        private readonly Task WriterTask;
        private readonly StringBuilder IndexBuilder = new StringBuilder("frame_id,sample_time_s,nonzero_voxels,filename,physical_mass_ug,float32_mass_relative_error\n");
        private readonly Stopwatch Runtime = Stopwatch.StartNew();
        private long EstimatedMemoryBytes;
        private long PeakEstimatedMemoryBytes;
        private long RecordedParticleSamples;
        private int NextFrameToQueue = 1;
        private int WrittenFrames;
        private bool Completed;

        internal ExactTimeSnapshotSeries()
        {
            Geometry = SnapshotGeometry.CaptureFromProgram();
            OutputDirectory = Path.GetFullPath(Program.SnapshotOutputDir);
            FramesDirectory = Path.Combine(OutputDirectory, "frames");
            FrameCount = ComputeFrameCount();
            if (FrameCount < 1)
                throw new InvalidDataException("ExactTime snapshot range contains no frames.");

            TileCountY = (Geometry.CellsY + TileEdge - 1) / TileEdge;
            TileCountZ = (Geometry.NKK + TileEdge - 1) / TileEdge;
            MemoryLimitBytes = checked((long)Program.SnapshotAccumulatorMemoryMB * 1024L * 1024L);
            int workerCount = Math.Max(1, Program.pOptions.MaxDegreeOfParallelism);
            ThreadBufferReserveBytes = checked((long)workerCount * ThreadBufferLimit * EstimatedContributionBytes);
            if (ThreadBufferReserveBytes >= MemoryLimitBytes)
                throw new InvalidDataException($"SnapshotAccumulatorMemoryMB={Program.SnapshotAccumulatorMemoryMB} is too small for {workerCount} thread buffers.");
            EstimatedMemoryBytes = ThreadBufferReserveBytes;
            PeakEstimatedMemoryBytes = ThreadBufferReserveBytes;

            PrepareOutputDirectory();
            CompactSnapshotFormat.WriteGeometryAtomic(Path.Combine(OutputDirectory, "geometry.g3dgeo"), Geometry);
            WriteSeriesManifest();

            ThreadBuffers = new ThreadLocal<SnapshotThreadBuffer>(() => new SnapshotThreadBuffer(), true);
            BoundedChannelOptions options = new BoundedChannelOptions(Program.SnapshotWriterQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false
            };
            WriterChannel = Channel.CreateBounded<SnapshotFramePayload>(options);
            WriterTask = Task.Run(WriterLoopAsync);

            string info = $"ExactTime compact snapshot series initialized: frames={FrameCount}, range=[{Program.SnapshotStartSeconds:0.###},{Program.SnapshotEndSeconds:0.###}] s, memory_cap={Program.SnapshotAccumulatorMemoryMB} MB, dir={OutputDirectory}";
            Console.WriteLine(info);
            ProgramWriters.LogfileGralCoreWrite(info);
        }

        internal void RecordParticle(
            double sampleTimeSeconds,
            float zCoordinate,
            float terrainHeight,
            double normalizedParticleMass,
            double xsi,
            double eta)
        {
            SnapshotThreadBuffer buffer = ThreadBuffers.Value;
            AccumulateParticle(buffer, sampleTimeSeconds, zCoordinate, terrainHeight,
                normalizedParticleMass, xsi, eta);
            if (buffer.Contributions.Count >= ThreadBufferLimit)
                FlushBuffer(buffer);
        }

        internal void RecordDeterministicFrame(
            double sampleTimeSeconds,
            IReadOnlyList<ExactTimeParticleRecord> orderedParticles)
        {
            if (orderedParticles == null)
                throw new ArgumentNullException(nameof(orderedParticles));
            SnapshotThreadBuffer deterministicBuffer = new SnapshotThreadBuffer();
            int previousParticleId = 0;
            foreach (ExactTimeParticleRecord particle in orderedParticles)
            {
                if (particle.ParticleId <= previousParticleId)
                    throw new InvalidDataException("Deterministic ExactTime particles must be strictly ordered by particle ID.");
                previousParticleId = particle.ParticleId;
                AccumulateParticle(deterministicBuffer, sampleTimeSeconds,
                    particle.ZCoordinate, particle.TerrainHeight, particle.NormalizedParticleMass,
                    particle.Xsi, particle.Eta, ordered: true);
            }
            // This path never consults ThreadLocal or worker identity.  One already ordered,
            // immutable frame is merged before it can be handed to the asynchronous writer.
            FlushBuffer(deterministicBuffer);
        }

        private void AccumulateParticle(
            SnapshotThreadBuffer buffer,
            double sampleTimeSeconds,
            float zCoordinate,
            float terrainHeight,
            double normalizedParticleMass,
            double xsi,
            double eta,
            bool ordered = false)
        {
            if (normalizedParticleMass <= 0.0 || !double.IsFinite(normalizedParticleMass))
                return;

            int frameId = GetFrameId(sampleTimeSeconds);
            if (frameId < 1 || frameId > FrameCount)
                return;

            int i = (int)(xsi / Program.DXK) + 1;
            int j = (int)(eta / Program.DYK) + 1;
            if (i < 1 || i > Geometry.CellsX || j < 1 || j > Geometry.CellsY)
                return;

            int k = TransientConcentration.BinarySearchTransient(zCoordinate - terrainHeight);
            if (k < 1 || k > Geometry.NKK)
                return;

            double physicalMassUg = normalizedParticleMass * Program.GridVolume * Program.TAUS;
            if (physicalMassUg <= 0.0 || !double.IsFinite(physicalMassUg))
                return;

            if (ordered)
                CoordinateBoxObservations.RecordOrdered(frameId, zCoordinate - terrainHeight, physicalMassUg, xsi, eta);
            else
                CoordinateBoxObservations.Record(frameId, zCoordinate - terrainHeight, physicalMassUg, xsi, eta);

            double cellVolume = Geometry.CellVolume(k);
            double concentration = physicalMassUg / cellVolume;
            long voxelId = Geometry.EncodeVoxelId(i, j, k);

            ContributionKey key = new ContributionKey(frameId, voxelId);
            if (buffer.Contributions.TryGetValue(key, out double oldConcentration))
                buffer.Contributions[key] = oldConcentration + concentration;
            else
                buffer.Contributions.Add(key, concentration);

            if (buffer.MassUgByFrame.TryGetValue(frameId, out double oldMass))
                buffer.MassUgByFrame[frameId] = oldMass + physicalMassUg;
            else
                buffer.MassUgByFrame.Add(frameId, physicalMassUg);

            Interlocked.Increment(ref RecordedParticleSamples);
        }

        internal void FlushThreadBuffers()
        {
            foreach (SnapshotThreadBuffer buffer in ThreadBuffers.Values)
                FlushBuffer(buffer);
        }

        internal void FlushFramesThrough(double completedSimulationTimeSeconds)
        {
            ThrowIfWriterFailed();
            FlushThreadBuffers();
            const double epsilon = 1e-9;
            while (NextFrameToQueue <= FrameCount)
            {
                double sampleTime = SampleTimeForFrame(NextFrameToQueue);
                if (sampleTime > completedSimulationTimeSeconds + epsilon)
                    break;

                SnapshotFramePayload payload = BuildFramePayload(NextFrameToQueue, sampleTime);
                QueueFrame(payload);
                NextFrameToQueue++;
            }
        }

        internal void CompleteAndWait()
        {
            if (Completed)
                return;
            Completed = true;
            FlushThreadBuffers();
            WriterChannel.Writer.TryComplete();
            WriterTask.GetAwaiter().GetResult();
            if (NextFrameToQueue != FrameCount + 1 || WrittenFrames != FrameCount)
            {
                throw new InvalidDataException(
                    $"ExactTime snapshot series is incomplete: queued={NextFrameToQueue - 1}/{FrameCount}, written={WrittenFrames}/{FrameCount}.");
            }
            Runtime.Stop();
            CompactSnapshotFormat.WriteTextAtomic(Path.Combine(OutputDirectory, "index.csv"), IndexBuilder.ToString());
            WriteRunSummary();
            ThreadBuffers.Dispose();

            string info = $"ExactTime compact snapshot series complete: frames={WrittenFrames}, samples={RecordedParticleSamples}, peak_estimated_memory={PeakEstimatedMemoryBytes / 1048576.0:0.0} MB, snapshot_runtime={Runtime.Elapsed.TotalSeconds:0.0} s";
            Console.WriteLine(info);
            ProgramWriters.LogfileGralCoreWrite(info);
        }

        internal void Abort()
        {
            if (Completed)
                return;
            Completed = true;
            WriterChannel.Writer.TryComplete(new OperationCanceledException("ExactTime snapshot series aborted."));
            try { WriterTask.GetAwaiter().GetResult(); } catch { }
            try { ThreadBuffers?.Dispose(); } catch { }
        }

        private void FlushBuffer(SnapshotThreadBuffer buffer)
        {
            if (buffer == null || (buffer.Contributions.Count == 0 && buffer.MassUgByFrame.Count == 0))
                return;

            foreach (KeyValuePair<ContributionKey, double> item in buffer.Contributions)
            {
                Geometry.DecodeVoxelId(item.Key.VoxelId, out int i, out int j, out int k);
                int tileX = (i - 1) >> 3;
                int tileY = (j - 1) >> 3;
                int tileZ = (k - 1) >> 3;
                long tileId = ((long)tileX * TileCountY + tileY) * TileCountZ + tileZ;
                int localIndex = (((i - 1) & 7) * TileEdge + ((j - 1) & 7)) * TileEdge + ((k - 1) & 7);

                FrameAccumulator frame = Frames.GetOrAdd(item.Key.FrameId, _ => new FrameAccumulator());
                Lazy<SnapshotTile> lazyTile = frame.Tiles.GetOrAdd(
                    tileId,
                    _ => new Lazy<SnapshotTile>(() => AllocateTile(tileX, tileY, tileZ), LazyThreadSafetyMode.ExecutionAndPublication));
                SnapshotTile tile = lazyTile.Value;
                tile.Add(localIndex, item.Value);
            }

            foreach (KeyValuePair<int, double> item in buffer.MassUgByFrame)
            {
                FrameMassAccumulator mass = FrameMasses.GetOrAdd(item.Key, _ => new FrameMassAccumulator());
                lock (mass.Sync)
                {
                    mass.MassUg += item.Value;
                }
            }

            buffer.Contributions.Clear();
            buffer.MassUgByFrame.Clear();
        }

        private SnapshotTile AllocateTile(int tileX, int tileY, int tileZ)
        {
            long initialBytes = EstimatedTileBaseBytes + EstimatedSparseArrayBytes(SparseTileInitialCapacity);
            ReserveMemory(initialBytes);
            try
            {
                return new SnapshotTile(this, tileX, tileY, tileZ, initialBytes);
            }
            catch
            {
                ReleaseMemory(initialBytes);
                throw;
            }
        }

        private void ReserveMemory(long bytes)
        {
            while (true)
            {
                long current = Volatile.Read(ref EstimatedMemoryBytes);
                long next = checked(current + bytes);
                if (next > MemoryLimitBytes)
                    throw new InvalidOperationException($"ExactTime snapshot accumulator memory limit exceeded: requested>{Program.SnapshotAccumulatorMemoryMB} MB. No concentration cells were filtered.");
                if (Interlocked.CompareExchange(ref EstimatedMemoryBytes, next, current) == current)
                {
                    UpdatePeakMemory(next);
                    return;
                }
            }
        }

        private void ReleaseMemory(long bytes)
        {
            if (bytes > 0)
                Interlocked.Add(ref EstimatedMemoryBytes, -bytes);
        }

        private static long EstimatedSparseArrayBytes(int capacity)
        {
            return EstimatedArrayHeaderBytes + capacity * (sizeof(ushort) + sizeof(double));
        }

        private static long EstimatedDenseArrayBytes => EstimatedArrayHeaderBytes + TileValueCount * sizeof(double);

        private void UpdatePeakMemory(long value)
        {
            while (true)
            {
                long peak = Volatile.Read(ref PeakEstimatedMemoryBytes);
                if (value <= peak || Interlocked.CompareExchange(ref PeakEstimatedMemoryBytes, value, peak) == peak)
                    return;
            }
        }

        private SnapshotFramePayload BuildFramePayload(int frameId, double sampleTime)
        {
            List<SnapshotFloatValue> values = new List<SnapshotFloatValue>();
            double reconstructedMassUg = 0.0;

            if (Frames.TryRemove(frameId, out FrameAccumulator frame))
            {
                foreach (Lazy<SnapshotTile> lazyTile in frame.Tiles.Values)
                {
                    SnapshotTile tile = lazyTile.Value;
                    tile.VisitNonZero((localIndex, concentration) =>
                    {
                        int localZ = localIndex & 7;
                        int localY = (localIndex >> 3) & 7;
                        int localX = (localIndex >> 6) & 7;
                        int i = tile.TileX * TileEdge + localX + 1;
                        int j = tile.TileY * TileEdge + localY + 1;
                        int k = tile.TileZ * TileEdge + localZ + 1;
                        if (i > Geometry.CellsX || j > Geometry.CellsY || k > Geometry.NKK)
                            throw new InvalidDataException($"Frame {frameId} tile contains an out-of-geometry local index.");
                        if (!double.IsFinite(concentration) || concentration < 0.0)
                            throw new InvalidDataException($"Frame {frameId} contains an invalid concentration value.");

                        float fileConcentration = (float)concentration;
                        if (fileConcentration == 0f || !float.IsFinite(fileConcentration))
                            throw new InvalidDataException($"Frame {frameId} concentration cannot be represented as float32 without loss to zero or infinity.");
                        long voxelId = Geometry.EncodeVoxelId(i, j, k);
                        values.Add(new SnapshotFloatValue(voxelId, fileConcentration));
                        reconstructedMassUg += concentration * Geometry.CellVolume(k);
                    });
                    tile.ReleaseAllMemory();
                }
            }

            double expectedMassUg = 0.0;
            if (FrameMasses.TryRemove(frameId, out FrameMassAccumulator frameMass))
            {
                lock (frameMass.Sync)
                    expectedMassUg = frameMass.MassUg;
            }

            double internalRelativeError = RelativeError(reconstructedMassUg, expectedMassUg);
            if (internalRelativeError > 1e-8)
                throw new InvalidDataException($"Frame {frameId} internal mass conservation failed: relative_error={internalRelativeError:E6}.");

            values.Sort((left, right) => left.VoxelId.CompareTo(right.VoxelId));
            double floatMassUg = 0.0;
            foreach (SnapshotFloatValue value in values)
            {
                Geometry.DecodeVoxelId(value.VoxelId, out _, out _, out int k);
                floatMassUg += value.Concentration * Geometry.CellVolume(k);
            }
            double floatRelativeError = RelativeError(floatMassUg, expectedMassUg);
            if (floatRelativeError > 1e-5)
                throw new InvalidDataException($"Frame {frameId} float32 mass conservation failed: relative_error={floatRelativeError:E6}.");

            return new SnapshotFramePayload(frameId, sampleTime, values, expectedMassUg, floatMassUg, floatRelativeError);
        }

        private void QueueFrame(SnapshotFramePayload payload)
        {
            ThrowIfWriterFailed();
            WriterChannel.Writer.WriteAsync(payload).AsTask().GetAwaiter().GetResult();
            ThrowIfWriterFailed();
        }

        private async Task WriterLoopAsync()
        {
            try
            {
                await foreach (SnapshotFramePayload payload in WriterChannel.Reader.ReadAllAsync())
                {
                    string fileName = $"frame_{payload.FrameId:D6}.g3df";
                    string path = Path.Combine(FramesDirectory, fileName);
                    CompactSnapshotFormat.WriteFrameAtomic(path, payload);
                    IndexBuilder.Append(payload.FrameId.ToString(CultureInfo.InvariantCulture)).Append(',')
                        .Append(payload.SampleTimeSeconds.ToString("0.#########", CultureInfo.InvariantCulture)).Append(',')
                        .Append(payload.Values.Count.ToString(CultureInfo.InvariantCulture)).Append(',')
                        .Append(fileName).Append(',')
                        .Append(payload.PhysicalMassUg.ToString("G17", CultureInfo.InvariantCulture)).Append(',')
                        .Append(payload.FloatMassRelativeError.ToString("G17", CultureInfo.InvariantCulture)).Append('\n');
                    Interlocked.Increment(ref WrittenFrames);
                }
            }
            catch (Exception ex)
            {
                WriterChannel.Writer.TryComplete(ex);
                throw;
            }
        }

        private void ThrowIfWriterFailed()
        {
            if (WriterTask.IsFaulted)
                WriterTask.GetAwaiter().GetResult();
        }

        private void PrepareOutputDirectory()
        {
            if (Directory.Exists(OutputDirectory) && Directory.EnumerateFileSystemEntries(OutputDirectory).Any())
                throw new IOException($"ExactTime snapshot output directory is not empty; refusing to overwrite: {OutputDirectory}");
            Directory.CreateDirectory(OutputDirectory);
            Directory.CreateDirectory(FramesDirectory);
        }

        private void WriteSeriesManifest()
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            object manifest = new
            {
                format = "GRAL Compact 3D Snapshot Series",
                format_version = 1,
                sampling_mode = "ExactTime",
                sample_semantics = "instantaneous particle-state box concentration; not a time average",
                concentration_unit = "ug/m3",
                mass_unit = "ug",
                first_sample_time_s = Program.SnapshotStartSeconds,
                sample_interval_s = Program.SnapshotIntervalSeconds,
                end_sample_time_s = Program.SnapshotEndSeconds,
                frame_count = FrameCount,
                include_initial_frame = Program.SnapshotIncludeInitialFrame,
                meteorological_window_s = Program.TAUS,
                max_integration_step_s = Program.ExactTimeMaxIntegrationStepSeconds,
                geometry_file = "geometry.g3dgeo",
                frames_directory = "frames",
                grid = new
                {
                    nii_header = Geometry.NII,
                    njj_header = Geometry.NJJ,
                    cells_x = Geometry.CellsX,
                    cells_y = Geometry.CellsY,
                    cells_z = Geometry.NKK,
                    dx_m = Geometry.DX,
                    dy_m = Geometry.DY,
                    origin_x_m = Geometry.OriginX,
                    origin_y_m = Geometry.OriginY
                },
                source_group_mode = "sum",
                emission_events_file = Path.GetFileName(Program.EmissionEventsFile),
                accumulator_memory_limit_mb = Program.SnapshotAccumulatorMemoryMB,
                writer_queue_capacity = Program.SnapshotWriterQueueCapacity,
                build = new
                {
                    assembly_version = assembly.GetName().Version?.ToString() ?? string.Empty,
                    module_mvid = assembly.ManifestModule.ModuleVersionId.ToString("D")
                }
            };
            string json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }) + "\n";
            CompactSnapshotFormat.WriteTextAtomic(Path.Combine(OutputDirectory, "series.json"), json);
        }

        private void WriteRunSummary()
        {
            object summary = new
            {
                completed = WrittenFrames == FrameCount,
                frames_written = WrittenFrames,
                expected_frames = FrameCount,
                particle_sample_contributions = RecordedParticleSamples,
                peak_estimated_accumulator_memory_bytes = PeakEstimatedMemoryBytes,
                peak_estimated_accumulator_memory_mb = PeakEstimatedMemoryBytes / 1048576.0,
                configured_memory_limit_mb = Program.SnapshotAccumulatorMemoryMB,
                max_integration_step_s = Program.ExactTimeMaxIntegrationStepSeconds,
                snapshot_manager_elapsed_s = Runtime.Elapsed.TotalSeconds
            };
            string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }) + "\n";
            CompactSnapshotFormat.WriteTextAtomic(Path.Combine(OutputDirectory, "run_summary.json"), json);
        }

        private int ComputeFrameCount()
        {
            double span = Program.SnapshotEndSeconds - Program.SnapshotStartSeconds;
            double raw = span / Program.SnapshotIntervalSeconds;
            long count = checked((long)Math.Floor(raw + 1e-9) + 1L);
            if (count > int.MaxValue)
                throw new InvalidDataException("ExactTime snapshot frame count exceeds Int32 capacity.");
            return (int)count;
        }

        private int GetFrameId(double sampleTime)
        {
            double raw = (sampleTime - Program.SnapshotStartSeconds) / Program.SnapshotIntervalSeconds;
            int frameId = checked((int)Math.Round(raw, MidpointRounding.AwayFromZero) + 1);
            double expected = SampleTimeForFrame(frameId);
            if (Math.Abs(expected - sampleTime) > 1e-7)
                throw new InvalidOperationException($"Particle sample time {sampleTime:G17} is not aligned to the configured ExactTime clock.");
            return frameId;
        }

        private double SampleTimeForFrame(int frameId)
        {
            return Program.SnapshotStartSeconds + (frameId - 1) * Program.SnapshotIntervalSeconds;
        }

        private static double RelativeError(double actual, double expected)
        {
            double scale = Math.Max(Math.Abs(expected), 1e-30);
            return Math.Abs(actual - expected) / scale;
        }

        private sealed class FrameAccumulator
        {
            internal readonly ConcurrentDictionary<long, Lazy<SnapshotTile>> Tiles = new ConcurrentDictionary<long, Lazy<SnapshotTile>>();
        }

        private sealed class FrameMassAccumulator
        {
            internal readonly object Sync = new object();
            internal double MassUg;
        }

        private sealed class SnapshotTile
        {
            private readonly object Sync = new object();
            private readonly ExactTimeSnapshotSeries Owner;
            private ushort[] SparseIndices;
            private double[] SparseValues;
            private double[] DenseValues;
            private int SparseCount;
            private long EstimatedBytes;
            internal readonly int TileX;
            internal readonly int TileY;
            internal readonly int TileZ;

            internal SnapshotTile(ExactTimeSnapshotSeries owner, int tileX, int tileY, int tileZ, long initialEstimatedBytes)
            {
                Owner = owner;
                TileX = tileX;
                TileY = tileY;
                TileZ = tileZ;
                SparseIndices = new ushort[SparseTileInitialCapacity];
                SparseValues = new double[SparseTileInitialCapacity];
                EstimatedBytes = initialEstimatedBytes;
            }

            internal void Add(int localIndex, double value)
            {
                lock (Sync)
                {
                    if (DenseValues != null)
                    {
                        DenseValues[localIndex] += value;
                        return;
                    }

                    for (int index = 0; index < SparseCount; index++)
                    {
                        if (SparseIndices[index] == localIndex)
                        {
                            SparseValues[index] += value;
                            return;
                        }
                    }

                    if (SparseCount >= SparseTileDenseThreshold)
                    {
                        UpgradeToDense(localIndex, value);
                        return;
                    }

                    if (SparseCount == SparseIndices.Length)
                        GrowSparseArrays();
                    SparseIndices[SparseCount] = (ushort)localIndex;
                    SparseValues[SparseCount] = value;
                    SparseCount++;
                }
            }

            internal void VisitNonZero(Action<int, double> visitor)
            {
                if (DenseValues != null)
                {
                    for (int localIndex = 0; localIndex < DenseValues.Length; localIndex++)
                    {
                        double value = DenseValues[localIndex];
                        if (value != 0.0)
                            visitor(localIndex, value);
                    }
                    return;
                }

                for (int index = 0; index < SparseCount; index++)
                {
                    double value = SparseValues[index];
                    if (value != 0.0)
                        visitor(SparseIndices[index], value);
                }
            }

            internal void ReleaseAllMemory()
            {
                long bytes = Interlocked.Exchange(ref EstimatedBytes, 0L);
                Owner.ReleaseMemory(bytes);
            }

            private void GrowSparseArrays()
            {
                int oldCapacity = SparseIndices.Length;
                int newCapacity = Math.Min(SparseTileDenseThreshold < 64 ? 64 : SparseTileDenseThreshold, oldCapacity * 2);
                if (newCapacity <= oldCapacity)
                    newCapacity = oldCapacity * 2;
                long oldArrayBytes = EstimatedSparseArrayBytes(oldCapacity);
                long newArrayBytes = EstimatedSparseArrayBytes(newCapacity);
                Owner.ReserveMemory(newArrayBytes);
                try
                {
                    ushort[] newIndices = new ushort[newCapacity];
                    double[] newValues = new double[newCapacity];
                    Array.Copy(SparseIndices, newIndices, SparseCount);
                    Array.Copy(SparseValues, newValues, SparseCount);
                    SparseIndices = newIndices;
                    SparseValues = newValues;
                    EstimatedBytes += newArrayBytes - oldArrayBytes;
                    Owner.ReleaseMemory(oldArrayBytes);
                }
                catch
                {
                    Owner.ReleaseMemory(newArrayBytes);
                    throw;
                }
            }

            private void UpgradeToDense(int newLocalIndex, double newValue)
            {
                long sparseArrayBytes = EstimatedSparseArrayBytes(SparseIndices.Length);
                long denseArrayBytes = EstimatedDenseArrayBytes;
                Owner.ReserveMemory(denseArrayBytes);
                try
                {
                    double[] dense = new double[TileValueCount];
                    for (int index = 0; index < SparseCount; index++)
                        dense[SparseIndices[index]] = SparseValues[index];
                    dense[newLocalIndex] += newValue;
                    DenseValues = dense;
                    SparseIndices = null;
                    SparseValues = null;
                    SparseCount = 0;
                    EstimatedBytes += denseArrayBytes - sparseArrayBytes;
                    Owner.ReleaseMemory(sparseArrayBytes);
                }
                catch
                {
                    Owner.ReleaseMemory(denseArrayBytes);
                    throw;
                }
            }
        }

        private sealed class SnapshotThreadBuffer
        {
            internal readonly Dictionary<ContributionKey, double> Contributions = new Dictionary<ContributionKey, double>(ThreadBufferLimit);
            internal readonly Dictionary<int, double> MassUgByFrame = new Dictionary<int, double>();
        }

        private readonly struct ContributionKey : IEquatable<ContributionKey>
        {
            internal readonly int FrameId;
            internal readonly long VoxelId;

            internal ContributionKey(int frameId, long voxelId)
            {
                FrameId = frameId;
                VoxelId = voxelId;
            }

            public bool Equals(ContributionKey other) => FrameId == other.FrameId && VoxelId == other.VoxelId;
            public override bool Equals(object obj) => obj is ContributionKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(FrameId, VoxelId);
        }
    }

    internal readonly struct SnapshotFloatValue
    {
        internal readonly long VoxelId;
        internal readonly float Concentration;

        internal SnapshotFloatValue(long voxelId, float concentration)
        {
            VoxelId = voxelId;
            Concentration = concentration;
        }
    }

    internal sealed class SnapshotFramePayload
    {
        internal readonly int FrameId;
        internal readonly double SampleTimeSeconds;
        internal readonly List<SnapshotFloatValue> Values;
        internal readonly double PhysicalMassUg;
        internal readonly double FloatMassUg;
        internal readonly double FloatMassRelativeError;

        internal SnapshotFramePayload(int frameId, double sampleTimeSeconds, List<SnapshotFloatValue> values, double physicalMassUg, double floatMassUg, double floatMassRelativeError)
        {
            FrameId = frameId;
            SampleTimeSeconds = sampleTimeSeconds;
            Values = values;
            PhysicalMassUg = physicalMassUg;
            FloatMassUg = floatMassUg;
            FloatMassRelativeError = floatMassRelativeError;
        }
    }

    internal sealed class SnapshotGeometry
    {
        internal int NII;
        internal int NJJ;
        internal int NKK;
        internal int CellsX;
        internal int CellsY;
        internal float DX;
        internal float DY;
        internal double OriginX;
        internal double OriginY;
        internal float[] Terrain;
        internal float[] LayerTop;
        internal float[] LayerThickness;

        internal static SnapshotGeometry CaptureFromProgram()
        {
            SnapshotGeometry geometry = new SnapshotGeometry
            {
                NII = Program.NII,
                NJJ = Program.NJJ,
                NKK = Program.NKK_Transient,
                CellsX = Program.NII + 1,
                CellsY = Program.NJJ + 1,
                DX = Program.DXK,
                DY = Program.DYK,
                OriginX = Program.IKOOAGRAL,
                OriginY = Program.JKOOAGRAL,
                Terrain = new float[(Program.NII + 1) * (Program.NJJ + 1)],
                LayerTop = new float[Program.NKK_Transient + 1],
                LayerThickness = new float[Program.NKK_Transient + 1]
            };

            for (int i = 1; i <= geometry.CellsX; i++)
            {
                for (int j = 1; j <= geometry.CellsY; j++)
                    geometry.Terrain[(i - 1) * geometry.CellsY + (j - 1)] = Program.AHK[i][j];
            }
            for (int k = 1; k <= geometry.NKK; k++)
            {
                geometry.LayerTop[k] = Program.HoKartTrans[k];
                geometry.LayerThickness[k] = Program.DZK_Trans[k];
            }
            geometry.Validate();
            return geometry;
        }

        internal void Validate()
        {
            if (NII < 1 || NJJ < 1 || NKK < 1 || CellsX != NII + 1 || CellsY != NJJ + 1)
                throw new InvalidDataException("Invalid compact snapshot geometry dimensions.");
            if (!(DX > 0f) || !(DY > 0f))
                throw new InvalidDataException("Invalid compact snapshot horizontal cell size.");
            if (Terrain == null || Terrain.Length != CellsX * CellsY)
                throw new InvalidDataException("Invalid compact snapshot terrain array.");
            if (LayerTop == null || LayerTop.Length != NKK + 1 || LayerThickness == null || LayerThickness.Length != NKK + 1)
                throw new InvalidDataException("Invalid compact snapshot vertical arrays.");
            for (int k = 1; k <= NKK; k++)
            {
                if (!(LayerThickness[k] > 0f) || !float.IsFinite(LayerThickness[k]))
                    throw new InvalidDataException($"Invalid compact snapshot layer thickness at k={k}.");
            }
        }

        internal double CellVolume(int k) => (double)DX * DY * LayerThickness[k];

        internal long EncodeVoxelId(int i, int j, int k)
        {
            return ((long)(i - 1) * CellsY + (j - 1)) * NKK + (k - 1);
        }

        internal void DecodeVoxelId(long voxelId, out int i, out int j, out int k)
        {
            long max = (long)CellsX * CellsY * NKK;
            if (voxelId < 0 || voxelId >= max)
                throw new InvalidDataException($"Voxel id {voxelId} is outside compact snapshot geometry.");
            k = (int)(voxelId % NKK) + 1;
            long horizontal = voxelId / NKK;
            j = (int)(horizontal % CellsY) + 1;
            i = (int)(horizontal / CellsY) + 1;
        }

        internal float TerrainAt(int i, int j) => Terrain[(i - 1) * CellsY + (j - 1)];
    }

    internal static class CompactSnapshotFormat
    {
        private const int FormatVersion = 1;
        private static readonly byte[] GeometryMagic = Encoding.ASCII.GetBytes("G3DGEO1\0");
        private static readonly byte[] FrameMagic = Encoding.ASCII.GetBytes("G3DFRM1\0");

        internal static void WriteGeometryAtomic(string path, SnapshotGeometry geometry)
        {
            WriteAtomic(path, stream =>
            {
                using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, true);
                writer.Write(GeometryMagic);
                writer.Write(FormatVersion);
                writer.Write(geometry.NII);
                writer.Write(geometry.NJJ);
                writer.Write(geometry.NKK);
                writer.Write(geometry.CellsX);
                writer.Write(geometry.CellsY);
                writer.Write(geometry.DX);
                writer.Write(geometry.DY);
                writer.Write(geometry.OriginX);
                writer.Write(geometry.OriginY);
                for (int k = 1; k <= geometry.NKK; k++) writer.Write(geometry.LayerTop[k]);
                for (int k = 1; k <= geometry.NKK; k++) writer.Write(geometry.LayerThickness[k]);
                foreach (float terrain in geometry.Terrain) writer.Write(terrain);
            });
        }

        internal static SnapshotGeometry ReadGeometry(string path)
        {
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using BinaryReader reader = new BinaryReader(stream, Encoding.UTF8, false);
            RequireMagic(reader.ReadBytes(GeometryMagic.Length), GeometryMagic, "geometry");
            int version = reader.ReadInt32();
            if (version != FormatVersion) throw new InvalidDataException($"Unsupported compact geometry version {version}.");
            SnapshotGeometry geometry = new SnapshotGeometry
            {
                NII = reader.ReadInt32(),
                NJJ = reader.ReadInt32(),
                NKK = reader.ReadInt32(),
                CellsX = reader.ReadInt32(),
                CellsY = reader.ReadInt32(),
                DX = reader.ReadSingle(),
                DY = reader.ReadSingle(),
                OriginX = reader.ReadDouble(),
                OriginY = reader.ReadDouble()
            };
            geometry.LayerTop = new float[geometry.NKK + 1];
            geometry.LayerThickness = new float[geometry.NKK + 1];
            for (int k = 1; k <= geometry.NKK; k++) geometry.LayerTop[k] = reader.ReadSingle();
            for (int k = 1; k <= geometry.NKK; k++) geometry.LayerThickness[k] = reader.ReadSingle();
            geometry.Terrain = new float[checked(geometry.CellsX * geometry.CellsY)];
            for (int index = 0; index < geometry.Terrain.Length; index++) geometry.Terrain[index] = reader.ReadSingle();
            if (stream.Position != stream.Length) throw new InvalidDataException("Compact geometry file has trailing bytes.");
            geometry.Validate();
            return geometry;
        }

        internal static void WriteFrameAtomic(string path, SnapshotFramePayload payload)
        {
            WriteAtomic(path, stream =>
            {
                using (BinaryWriter header = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    header.Write(FrameMagic);
                    header.Write(FormatVersion);
                    header.Write(payload.FrameId);
                    header.Write(payload.SampleTimeSeconds);
                    header.Write((long)payload.Values.Count);
                    header.Write(payload.PhysicalMassUg);
                    header.Write(payload.FloatMassUg);
                    header.Write(payload.FloatMassRelativeError);
                }
                using DeflateStream compressed = new DeflateStream(stream, CompressionLevel.Fastest, true);
                using BinaryWriter writer = new BinaryWriter(compressed, Encoding.UTF8, false);
                foreach (SnapshotFloatValue value in payload.Values)
                {
                    writer.Write(value.VoxelId);
                    writer.Write(value.Concentration);
                }
            });
        }

        internal static SnapshotFramePayload ReadFrame(string path, SnapshotGeometry geometry)
        {
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            int frameId;
            double sampleTime;
            long count;
            double physicalMass;
            double floatMassHeader;
            double floatErrorHeader;
            using (BinaryReader header = new BinaryReader(stream, Encoding.UTF8, true))
            {
                RequireMagic(header.ReadBytes(FrameMagic.Length), FrameMagic, "frame");
                int version = header.ReadInt32();
                if (version != FormatVersion) throw new InvalidDataException($"Unsupported compact frame version {version}.");
                frameId = header.ReadInt32();
                sampleTime = header.ReadDouble();
                count = header.ReadInt64();
                physicalMass = header.ReadDouble();
                floatMassHeader = header.ReadDouble();
                floatErrorHeader = header.ReadDouble();
            }
            if (count < 0 || count > int.MaxValue)
                throw new InvalidDataException($"Compact frame entry count {count} is unsupported.");
            if (frameId < 1 || !double.IsFinite(sampleTime) || sampleTime < 0.0 ||
                !double.IsFinite(physicalMass) || physicalMass < 0.0 ||
                !double.IsFinite(floatMassHeader) || floatMassHeader < 0.0 ||
                !double.IsFinite(floatErrorHeader) || floatErrorHeader < 0.0)
            {
                throw new InvalidDataException("Compact frame header contains an invalid id, time, mass, or relative error.");
            }

            List<SnapshotFloatValue> values = new List<SnapshotFloatValue>((int)count);
            using (DeflateStream compressed = new DeflateStream(stream, CompressionMode.Decompress, true))
            using (BinaryReader reader = new BinaryReader(compressed, Encoding.UTF8, false))
            {
                long previous = -1;
                for (long index = 0; index < count; index++)
                {
                    long voxelId = reader.ReadInt64();
                    float concentration = reader.ReadSingle();
                    if (voxelId <= previous)
                        throw new InvalidDataException("Compact frame voxel ids are not strictly increasing.");
                    geometry.DecodeVoxelId(voxelId, out _, out _, out _);
                    if (!(concentration > 0f) || !float.IsFinite(concentration))
                        throw new InvalidDataException("Compact frame contains a non-positive or non-finite stored concentration.");
                    values.Add(new SnapshotFloatValue(voxelId, concentration));
                    previous = voxelId;
                }
            }

            double floatMass = 0.0;
            foreach (SnapshotFloatValue value in values)
            {
                geometry.DecodeVoxelId(value.VoxelId, out _, out _, out int k);
                floatMass += value.Concentration * geometry.CellVolume(k);
            }
            double relativeError = Math.Abs(floatMass - physicalMass) / Math.Max(Math.Abs(physicalMass), 1e-30);
            if (Math.Abs(floatMass - floatMassHeader) > Math.Max(1e-8, Math.Abs(floatMassHeader) * 1e-12))
                throw new InvalidDataException("Compact frame float32 mass header does not match its stored values.");
            if (Math.Abs(relativeError - floatErrorHeader) > Math.Max(1e-12, Math.Abs(floatErrorHeader) * 1e-8))
                throw new InvalidDataException("Compact frame relative-error header does not match its stored values.");
            if (relativeError > 1e-5)
                throw new InvalidDataException($"Compact frame float32 mass error exceeds 1e-5: {relativeError:E6}.");

            return new SnapshotFramePayload(frameId, sampleTime, values, physicalMass, floatMass, relativeError);
        }

        internal static void WriteTextAtomic(string path, string content)
        {
            WriteAtomic(path, stream =>
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            });
        }

        internal static void WriteAtomic(string path, Action<FileStream> write)
        {
            string fullPath = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
            Directory.CreateDirectory(directory);
            if (File.Exists(fullPath))
                throw new IOException($"Refusing to overwrite existing snapshot output: {fullPath}");
            string temporary = Path.Combine(directory, "." + Path.GetFileName(fullPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    write(stream);
                    stream.Flush(true);
                }
                File.Move(temporary, fullPath, false);
            }
            catch
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                throw;
            }
        }

        private static void RequireMagic(byte[] actual, byte[] expected, string kind)
        {
            if (!actual.SequenceEqual(expected))
                throw new InvalidDataException($"Invalid compact snapshot {kind} magic.");
        }
    }

    internal static class ExactTimeSnapshotConverter
    {
        internal static bool TryHandleCommand(string[] args, out int exitCode)
        {
            exitCode = 0;
            if (args == null || args.Length == 0 || !string.Equals(args[0], "snapshots", StringComparison.OrdinalIgnoreCase))
                return false;

            try
            {
                if (args.Length >= 2 && string.Equals(args[1], "selftest", StringComparison.OrdinalIgnoreCase))
                {
                    RunSelfTest();
                    exitCode = 0;
                    return true;
                }
                if (args.Length >= 2 && string.Equals(args[1], "validate", StringComparison.OrdinalIgnoreCase))
                {
                    ValidateSeries(GetOption(args, "--input"));
                    exitCode = 0;
                    return true;
                }
                if (args.Length < 2 || !string.Equals(args[1], "convert", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Usage: GRAL.exe snapshots convert --input <3D_Snapshots> --output <3D_Snapshots_C3D> (or: snapshots validate --input <3D_Snapshots>; snapshots selftest)");
                string input = GetOption(args, "--input");
                string output = GetOption(args, "--output");
                ConvertSeries(input, output);
                exitCode = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Snapshot conversion failed: " + ex.Message);
                exitCode = 1;
            }
            return true;
        }

        private static void RunSelfTest()
        {
            string temporaryRoot = Path.Combine(Path.GetTempPath(), "gral-snapshot-selftest-" + Guid.NewGuid().ToString("N"));
            string input = Path.Combine(temporaryRoot, "compact");
            string frames = Path.Combine(input, "frames");
            string output = Path.Combine(temporaryRoot, "c3d");
            string originalCurrentDirectory = Directory.GetCurrentDirectory();
            Directory.CreateDirectory(frames);
            try
            {
                Directory.SetCurrentDirectory(temporaryRoot);
                SnapshotGeometry geometry = new SnapshotGeometry
                {
                    NII = 1,
                    NJJ = 1,
                    NKK = 2,
                    CellsX = 2,
                    CellsY = 2,
                    DX = 10f,
                    DY = 10f,
                    OriginX = 100.0,
                    OriginY = 200.0,
                    Terrain = new float[4],
                    LayerTop = new[] { 0f, 1f, 3f },
                    LayerThickness = new[] { 0f, 1f, 2f }
                };
                geometry.Validate();
                List<SnapshotFloatValue> values = new List<SnapshotFloatValue>
                {
                    new SnapshotFloatValue(geometry.EncodeVoxelId(1, 1, 1), 2f),
                    new SnapshotFloatValue(geometry.EncodeVoxelId(2, 2, 2), 3f)
                };
                double physicalMass = 2.0 * geometry.CellVolume(1) + 3.0 * geometry.CellVolume(2);
                SnapshotFramePayload payload = new SnapshotFramePayload(1, 1.0, values, physicalMass, physicalMass, 0.0);
                CompactSnapshotFormat.WriteGeometryAtomic(Path.Combine(input, "geometry.g3dgeo"), geometry);
                CompactSnapshotFormat.WriteFrameAtomic(Path.Combine(frames, "frame_000001.g3df"), payload);

                SnapshotGeometry readGeometry = CompactSnapshotFormat.ReadGeometry(Path.Combine(input, "geometry.g3dgeo"));
                SnapshotFramePayload readFrame = CompactSnapshotFormat.ReadFrame(Path.Combine(frames, "frame_000001.g3df"), readGeometry);
                if (readFrame.FrameId != 1 || Math.Abs(readFrame.SampleTimeSeconds - 1.0) > 1e-12 || readFrame.Values.Count != 2)
                    throw new InvalidDataException("Compact frame round-trip self-test failed.");

                double oldFirst = Program.SnapshotStartSeconds;
                double oldEnd = Program.SnapshotEndSeconds;
                double oldInterval = Program.SnapshotIntervalSeconds;
                double oldMaxIntegrationStep = Program.ExactTimeMaxIntegrationStepSeconds;
                try
                {
                    Program.SnapshotStartSeconds = 1.0;
                    Program.SnapshotEndSeconds = 3.0;
                    Program.SnapshotIntervalSeconds = 1.0;
                    Program.ExactTimeMaxIntegrationStepSeconds = 0.25;
                    if (EmissionEventScheduler.ComputeFirstSampleAtOrAfter(0.0) != 1.0 ||
                        EmissionEventScheduler.ComputeFirstSampleAtOrAfter(1.0) != 1.0 ||
                        EmissionEventScheduler.ComputeFirstSampleAtOrAfter(1.2) != 2.0)
                    {
                        throw new InvalidDataException("ExactTime release/sample boundary self-test failed.");
                    }
                    ValidateAnalyticEventClock(0.7f);
                    ValidateAnalyticEventClock(0.11f);
                    float boundedStep = 0.4f;
                    Zeitschleife.ClampExactEventTimeStep(ref boundedStep, 0.0, 1.0, 300.0);
                    if (Math.Abs(boundedStep - 0.25f) > 1e-7f)
                        throw new InvalidDataException("ExactTime maximum integration-step self-test failed.");
                }
                finally
                {
                    Program.SnapshotStartSeconds = oldFirst;
                    Program.SnapshotEndSeconds = oldEnd;
                    Program.SnapshotIntervalSeconds = oldInterval;
                    Program.ExactTimeMaxIntegrationStepSeconds = oldMaxIntegrationStep;
                }

                string legacyTimeseriesPath = Path.Combine(temporaryRoot, "emissions_timeseries.txt");
                File.WriteAllText(legacyTimeseriesPath, "1\n", new UTF8Encoding(false));
                bool legacyConflictRejected = false;
                try
                {
                    EmissionEventScheduler.RejectLegacyEmissionTimeseriesFile();
                }
                catch (InvalidDataException)
                {
                    legacyConflictRejected = true;
                }
                File.Delete(legacyTimeseriesPath);
                if (!legacyConflictRejected)
                    throw new InvalidDataException("ExactTime legacy emission-timeseries conflict self-test failed.");

                ConvertSeries(input, output);
                string c3dPath = Path.Combine(output, "frame_000001.c3d");
                using FileStream c3dStream = new FileStream(c3dPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using ZipArchive archive = new ZipArchive(c3dStream, ZipArchiveMode.Read, false);
                ZipArchiveEntry entry = archive.GetEntry("frame_000001.c3d") ?? throw new InvalidDataException("C3D self-test archive entry is missing.");
                using Stream entryStream = entry.Open();
                using BinaryReader reader = new BinaryReader(entryStream, Encoding.UTF8, false);
                if (reader.ReadInt32() != 2 || reader.ReadInt32() != 1 || reader.ReadInt32() != 1 || Math.Abs(reader.ReadSingle() - 10f) > 1e-6f)
                    throw new InvalidDataException("C3D self-test header mismatch.");
                for (int i = 1; i <= geometry.CellsX; i++)
                {
                    float expectedX = (float)(i * geometry.DX - geometry.DX * 0.5 + geometry.OriginX);
                    if (Math.Abs(reader.ReadSingle() - expectedX) > 1e-6f)
                        throw new InvalidDataException("C3D self-test x coordinate mismatch.");
                    for (int j = 1; j <= geometry.CellsY; j++)
                    {
                        float expectedY = (float)(j * geometry.DY - geometry.DY * 0.5 + geometry.OriginY);
                        float terrain = geometry.TerrainAt(i, j);
                        if (Math.Abs(reader.ReadSingle() - expectedY) > 1e-6f || Math.Abs(reader.ReadSingle() - terrain) > 1e-6f)
                            throw new InvalidDataException("C3D self-test horizontal geometry mismatch.");
                        for (int k = 1; k <= geometry.NKK; k++)
                        {
                            float expectedZ = terrain + geometry.LayerTop[k] - geometry.LayerThickness[k] * 0.5f;
                            float expectedConcentration = (i == 1 && j == 1 && k == 1) ? 2f :
                                (i == 2 && j == 2 && k == 2) ? 3f : 0f;
                            if (Math.Abs(reader.ReadSingle() - expectedZ) > 1e-6f ||
                                reader.ReadSingle() != expectedConcentration)
                            {
                                throw new InvalidDataException("C3D self-test concentration payload mismatch.");
                            }
                        }
                    }
                }
                if (entryStream.ReadByte() != -1)
                    throw new InvalidDataException("C3D self-test found trailing payload bytes.");

                string eventsPath = Path.Combine(temporaryRoot, "GRAL_Emission_Events.csv");
                File.WriteAllText(eventsPath,
                    "event_id,source_type,source_id,mode,start_s,end_s,total_mass_kg,rate_kg_s,particle_count\n" +
                    "E001,Volume,1,instant_mass,0,,2,,3\n" +
                    "E002,Volume,1,constant_rate,20,22,,0.5,4\n",
                    new UTF8Encoding(false));
                Program.TAUS = 300;
                Program.GridVolume = 1f;
                Program.PS_Count = 0; Program.PS_PartNumb = new int[1];
                Program.TS_Count = 0; Program.TS_PartNumb = new int[1];
                Program.LS_Count = 0; Program.LS_PartNumb = new int[1];
                Program.AS_Count = 0; Program.AS_PartNumb = new int[1];
                Program.VS_Count = 1; Program.VS_PartNumb = new int[2];
                EmissionEventScheduler.LoadAndValidate(eventsPath);
                int eventParticleCount = EmissionEventScheduler.ConfigureParticleCounts(out _);
                if (eventParticleCount != 7 || Program.VS_PartNumb[1] != 7 || Math.Abs(EmissionEventScheduler.LoadedTotalPhysicalMassKg - 3.0) > 1e-12)
                    throw new InvalidDataException("Emission-event CSV parse/allocation self-test failed.");
                EmissionEventScheduler.Clear();

                string fullSeries = Path.Combine(temporaryRoot, "series-300");
                string fullC3d = Path.Combine(temporaryRoot, "series-300-c3d");
                Program.NII = 1;
                Program.NJJ = 1;
                Program.NKK_Transient = 2;
                Program.DXK = 10f;
                Program.DYK = 10f;
                Program.IKOOAGRAL = 0;
                Program.JKOOAGRAL = 0;
                Program.AHK = new float[3][];
                for (int i = 0; i < Program.AHK.Length; i++) Program.AHK[i] = new float[3];
                Program.HoKartTrans = new[] { 0f, 1f, 3f };
                Program.DZK_Trans = new[] { 0f, 1f, 2f };
                Program.SnapshotStartSeconds = 1.0;
                Program.SnapshotEndSeconds = 300.0;
                Program.SnapshotIntervalSeconds = 1.0;
                Program.SnapshotIncludeInitialFrame = false;
                Program.SnapshotOutputDir = fullSeries;
                Program.SnapshotOutputFormat = "CompactSeries";
                Program.SnapshotAccumulatorMemoryMB = 16;
                Program.SnapshotWriterQueueCapacity = 2;
                Program.EmissionEventsFile = eventsPath;
                Program.pOptions.MaxDegreeOfParallelism = 1;
                ExactTimeSnapshotManager.Start();
                try
                {
                    double normalizedMass = 1.0 / (Program.GridVolume * Program.TAUS);
                    for (int second = 1; second <= 300; second++)
                        ExactTimeSnapshotManager.RecordParticle(second, 0.5f, 0f, normalizedMass, 5.0, 5.0);
                    ExactTimeSnapshotManager.FlushFramesThrough(300.0);
                    ExactTimeSnapshotManager.CompleteAndWait();
                }
                catch
                {
                    ExactTimeSnapshotManager.Abort();
                    throw;
                }

                string[] generatedFrames = Directory.GetFiles(Path.Combine(fullSeries, "frames"), "frame_*.g3df");
                if (generatedFrames.Length != 300)
                    throw new InvalidDataException($"Expected 300 compact self-test frames, found {generatedFrames.Length}.");
                SnapshotGeometry fullGeometry = CompactSnapshotFormat.ReadGeometry(Path.Combine(fullSeries, "geometry.g3dgeo"));
                SnapshotFramePayload firstFrame = CompactSnapshotFormat.ReadFrame(Path.Combine(fullSeries, "frames", "frame_000001.g3df"), fullGeometry);
                SnapshotFramePayload lastFrame = CompactSnapshotFormat.ReadFrame(Path.Combine(fullSeries, "frames", "frame_000300.g3df"), fullGeometry);
                if (firstFrame.SampleTimeSeconds != 1.0 || lastFrame.SampleTimeSeconds != 300.0 || firstFrame.Values.Count != 1 || lastFrame.Values.Count != 1)
                    throw new InvalidDataException("The 300-frame ExactTime series has incorrect frame labels or contents.");
                ConvertSeries(fullSeries, fullC3d);
                if (Directory.GetFiles(fullC3d, "frame_*.c3d").Length != 300)
                    throw new InvalidDataException("The 300-frame C3D conversion is incomplete.");

                Console.WriteLine("ExactTime snapshot self-test passed: exclusive event CSV, bounded integration step, analytic boundary clock, 300 exact-time frames, float32 mass, compact round-trip, and C3D conversion.");
            }
            finally
            {
                try
                {
                    Directory.SetCurrentDirectory(originalCurrentDirectory);
                    if (Directory.Exists(temporaryRoot))
                        Directory.Delete(temporaryRoot, true);
                }
                catch { }
            }
        }

        private static void ValidateAnalyticEventClock(float physicsStep)
        {
            const double velocity = 2.5;
            const double meteorologicalEnd = 3.0;
            double currentTime = 0.0;
            double nextSampleTime = 1.0;
            double position = 0.0;
            int samples = 0;

            while (currentTime < meteorologicalEnd - 1e-10)
            {
                float usedStep = physicsStep;
                Zeitschleife.ClampExactEventTimeStep(ref usedStep, currentTime, nextSampleTime, meteorologicalEnd);
                position += velocity * usedStep;
                currentTime = Zeitschleife.AdvanceExactEventClock(currentTime, usedStep, nextSampleTime, meteorologicalEnd);
                if (Math.Abs(currentTime - nextSampleTime) <= 1e-8)
                {
                    samples++;
                    double expectedPosition = velocity * nextSampleTime;
                    if (Math.Abs(position - expectedPosition) > 2e-6)
                        throw new InvalidDataException($"ExactTime analytic trajectory failed at t={nextSampleTime:G17} s with physics step {physicsStep:G9} s.");
                    nextSampleTime += 1.0;
                }
            }

            if (samples != 3)
                throw new InvalidDataException($"ExactTime analytic trajectory produced {samples} samples instead of 3.");
        }

        private static void ValidateSeries(string inputDirectory)
        {
            string input = Path.GetFullPath(inputDirectory);
            SnapshotGeometry geometry = CompactSnapshotFormat.ReadGeometry(Path.Combine(input, "geometry.g3dgeo"));
            string[] frameFiles = Directory.GetFiles(Path.Combine(input, "frames"), "frame_*.g3df")
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            if (frameFiles.Length == 0)
                throw new InvalidDataException("Compact snapshot series contains no frame files.");

            SnapshotFramePayload first = null;
            SnapshotFramePayload last = null;
            double priorTime = double.NegativeInfinity;
            for (int index = 0; index < frameFiles.Length; index++)
            {
                SnapshotFramePayload frame = CompactSnapshotFormat.ReadFrame(frameFiles[index], geometry);
                if (frame.FrameId != index + 1)
                    throw new InvalidDataException($"Frame sequence is incomplete: expected {index + 1}, found {frame.FrameId}.");
                if (!(frame.SampleTimeSeconds > priorTime))
                    throw new InvalidDataException($"Frame {frame.FrameId} sample time is not strictly increasing.");
                priorTime = frame.SampleTimeSeconds;
                first ??= frame;
                last = frame;
            }

            (double firstX, double firstY, double firstZ) = ComputeMassCentroid(first, geometry);
            (double lastX, double lastY, double lastZ) = ComputeMassCentroid(last, geometry);
            Console.WriteLine($"Validated compact ExactTime series: frames={frameFiles.Length}, first_t={first.SampleTimeSeconds:0.#########} s, last_t={last.SampleTimeSeconds:0.#########} s");
            Console.WriteLine($"First frame: nonzero={first.Values.Count}, mass={first.PhysicalMassUg / 1e9:G17} kg, centroid=({firstX:0.###},{firstY:0.###},{firstZ:0.###}) m");
            Console.WriteLine($"Last frame: nonzero={last.Values.Count}, mass={last.PhysicalMassUg / 1e9:G17} kg, centroid=({lastX:0.###},{lastY:0.###},{lastZ:0.###}) m");
        }

        private static (double X, double Y, double Z) ComputeMassCentroid(SnapshotFramePayload frame, SnapshotGeometry geometry)
        {
            if (frame == null || frame.Values.Count == 0 || frame.PhysicalMassUg <= 0.0)
                return (double.NaN, double.NaN, double.NaN);
            double xMass = 0.0;
            double yMass = 0.0;
            double zMass = 0.0;
            double massSum = 0.0;
            foreach (SnapshotFloatValue value in frame.Values)
            {
                geometry.DecodeVoxelId(value.VoxelId, out int i, out int j, out int k);
                double mass = value.Concentration * geometry.CellVolume(k);
                double x = i * geometry.DX - geometry.DX * 0.5 + geometry.OriginX;
                double y = j * geometry.DY - geometry.DY * 0.5 + geometry.OriginY;
                double z = geometry.TerrainAt(i, j) + geometry.LayerTop[k] - geometry.LayerThickness[k] * 0.5;
                xMass += x * mass;
                yMass += y * mass;
                zMass += z * mass;
                massSum += mass;
            }
            return massSum > 0.0 ? (xMass / massSum, yMass / massSum, zMass / massSum) : (double.NaN, double.NaN, double.NaN);
        }

        private static void ConvertSeries(string inputDirectory, string outputDirectory)
        {
            string input = Path.GetFullPath(inputDirectory);
            string output = Path.GetFullPath(outputDirectory);
            SnapshotGeometry geometry = CompactSnapshotFormat.ReadGeometry(Path.Combine(input, "geometry.g3dgeo"));
            string framesDirectory = Path.Combine(input, "frames");
            string[] frameFiles = Directory.GetFiles(framesDirectory, "frame_*.g3df").OrderBy(path => path, StringComparer.Ordinal).ToArray();
            if (frameFiles.Length == 0)
                throw new InvalidDataException("Compact snapshot series contains no frame files.");
            if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
                throw new IOException($"C3D output directory is not empty; refusing to overwrite: {output}");
            Directory.CreateDirectory(output);

            StringBuilder index = new StringBuilder("frame_id,sample_time_s,nonzero_voxels,filename\n");
            int expectedFrame = 1;
            foreach (string frameFile in frameFiles)
            {
                SnapshotFramePayload frame = CompactSnapshotFormat.ReadFrame(frameFile, geometry);
                if (frame.FrameId != expectedFrame)
                    throw new InvalidDataException($"Compact frame sequence is incomplete: expected frame {expectedFrame}, found {frame.FrameId}.");
                string outputName = $"frame_{frame.FrameId:D6}.c3d";
                WriteC3DAtomic(Path.Combine(output, outputName), outputName, geometry, frame);
                index.Append(frame.FrameId.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(frame.SampleTimeSeconds.ToString("0.#########", CultureInfo.InvariantCulture)).Append(',')
                    .Append(frame.Values.Count.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(outputName).Append('\n');
                expectedFrame++;
            }
            CompactSnapshotFormat.WriteTextAtomic(Path.Combine(output, "index.csv"), index.ToString());
            Console.WriteLine($"Converted {frameFiles.Length} ExactTime frames to C3D: {output}");
        }

        private static void WriteC3DAtomic(string path, string entryName, SnapshotGeometry geometry, SnapshotFramePayload frame)
        {
            CompactSnapshotFormat.WriteAtomic(path, stream =>
            {
                using ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create, true);
                ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                using BinaryWriter writer = new BinaryWriter(entry.Open(), Encoding.UTF8, false);
                writer.Write(geometry.NKK);
                writer.Write(geometry.NJJ);
                writer.Write(geometry.NII);
                writer.Write(geometry.DX);

                int sparseIndex = 0;
                for (int i = 1; i <= geometry.CellsX; i++)
                {
                    float x = (float)(i * geometry.DX - geometry.DX * 0.5 + geometry.OriginX);
                    writer.Write(x);
                    for (int j = 1; j <= geometry.CellsY; j++)
                    {
                        float y = (float)(j * geometry.DY - geometry.DY * 0.5 + geometry.OriginY);
                        float terrain = geometry.TerrainAt(i, j);
                        writer.Write(y);
                        writer.Write(terrain);
                        for (int k = 1; k <= geometry.NKK; k++)
                        {
                            float z = terrain + geometry.LayerTop[k] - geometry.LayerThickness[k] * 0.5f;
                            writer.Write(z);
                            long voxelId = geometry.EncodeVoxelId(i, j, k);
                            float concentration = 0f;
                            if (sparseIndex < frame.Values.Count && frame.Values[sparseIndex].VoxelId == voxelId)
                            {
                                concentration = frame.Values[sparseIndex].Concentration;
                                sparseIndex++;
                            }
                            writer.Write(concentration);
                        }
                    }
                }
                if (sparseIndex != frame.Values.Count)
                    throw new InvalidDataException($"Frame {frame.FrameId} contains voxel ids that were not consumed by the C3D geometry traversal.");
            });
        }

        private static string GetOption(string[] args, string name)
        {
            for (int index = 2; index < args.Length; index++)
            {
                if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
                {
                    if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"Missing value for {name}.");
                    return args[index + 1];
                }
                string prefix = name + "=";
                if (args[index].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return args[index].Substring(prefix.Length);
            }
            throw new ArgumentException($"Required option {name} was not provided.");
        }
    }
}
