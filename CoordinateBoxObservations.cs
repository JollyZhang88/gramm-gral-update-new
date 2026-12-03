// Passive finite-volume sampler restored from the Physical39 source archive.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GRAL_2001
{
    internal static class CoordinateBoxObservations
    {
        internal const string ConfigFile = "GRAL_CoordinateBoxes.json";
        private const string ValuesFile = "coordinate_boxes.tsv";
        private const string MetadataFile = "coordinate_boxes.meta.json";
        private const string SummaryFile = "coordinate_boxes.summary.json";
        private static Sink Active;

        private sealed class Point
        {
            internal string Id;
            internal double X, Y, Z, Width, Length, Thickness;
        }
        private sealed class Plan
        {
            internal bool Enabled;
            internal double Width = 2, Length = 2, Thickness = .2;
            internal long MemoryCapBytes = 128L * 1024 * 1024;
            internal readonly List<Point> Points = new List<Point>();
        }
        private static void KnownKeys(JsonElement obj, params string[] allowed)
        {
            if (obj.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a JSON object.");
            var known = new HashSet<string>(allowed, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in obj.EnumerateObject())
                if (!known.Contains(p.Name) || !seen.Add(p.Name))
                    throw new InvalidDataException("Unknown or duplicate coordinate-box property: " + p.Name);
        }
        private static Plan Parse(string text)
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            JsonElement root = doc.RootElement;
            KnownKeys(root, "schema", "enabled", "box_size_x_m", "box_size_y_m", "box_size_z_m", "memory_cap_mib", "points");
            if (root.GetProperty("schema").GetString() != "CoordinateBoxesV1")
                throw new InvalidDataException("Coordinate box schema must be CoordinateBoxesV1.");
            var p = new Plan { Enabled = root.GetProperty("enabled").GetBoolean() };
            if (!p.Enabled) return p;
            p.Width = root.GetProperty("box_size_x_m").GetDouble();
            p.Length = root.GetProperty("box_size_y_m").GetDouble();
            p.Thickness = root.GetProperty("box_size_z_m").GetDouble();
            if (root.TryGetProperty("memory_cap_mib", out var mem))
                p.MemoryCapBytes = checked(mem.GetInt64() * 1024 * 1024);
            if (!double.IsFinite(p.Width) || !double.IsFinite(p.Length) || !double.IsFinite(p.Thickness) ||
                p.Width <= 0 || p.Length <= 0 || p.Thickness <= 0 ||
                p.MemoryCapBytes < 1024 * 1024 || p.MemoryCapBytes > 2048L * 1024 * 1024)
                throw new InvalidDataException("Invalid box dimensions or memory ceiling.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in root.GetProperty("points").EnumerateArray())
            {
                KnownKeys(row, "id", "x_m", "y_m", "z_m", "box_size_x_m", "box_size_y_m", "box_size_z_m");
                var pt = new Point { Id = row.GetProperty("id").GetString(), X = row.GetProperty("x_m").GetDouble(),
                    Y = row.GetProperty("y_m").GetDouble(), Z = row.GetProperty("z_m").GetDouble(),
                    Width = row.TryGetProperty("box_size_x_m", out var wx) ? wx.GetDouble() : p.Width,
                    Length = row.TryGetProperty("box_size_y_m", out var wy) ? wy.GetDouble() : p.Length,
                    Thickness = row.TryGetProperty("box_size_z_m", out var wz) ? wz.GetDouble() : p.Thickness };
                if (string.IsNullOrWhiteSpace(pt.Id) || pt.Id.Length > 100 || !ids.Add(pt.Id) ||
                    pt.Id.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0 ||
                    !double.IsFinite(pt.X) || !double.IsFinite(pt.Y) || !double.IsFinite(pt.Z) ||
                    !double.IsFinite(pt.Width) || !double.IsFinite(pt.Length) || !double.IsFinite(pt.Thickness) ||
                    pt.Width <= 0 || pt.Length <= 0 || pt.Thickness <= 0 || pt.Z < pt.Thickness / 2)
                    throw new InvalidDataException("Invalid ID or coordinates for a coordinate box.");
                p.Points.Add(pt);
            }
            if (p.Points.Count < 1 || p.Points.Count > 10000)
                throw new InvalidDataException("Coordinate boxes require 1..10000 points.");
            return p;
        }
        private static Plan ReadPlan() => File.Exists(ConfigFile) ? Parse(File.ReadAllText(ConfigFile)) : new Plan();

        internal static bool TryValidateBeforeAnyOutput(out string error)
        {
            error = string.Empty;
            try
            {
                Plan p = ReadPlan();
                if (!p.Enabled) return true;
                foreach (string f in new[] { ValuesFile, MetadataFile, SummaryFile })
                    if (File.Exists(f)) throw new IOException(f + " exists; use a fresh directory.");
                var cfg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string raw in File.ReadLines("GRAL_3D_Snapshots.txt"))
                {
                    string line = raw.Split('#')[0].Trim(); int at = line.IndexOf('=');
                    if (at > 0) cfg[line[..at].Trim()] = line[(at + 1)..].Trim();
                }
                if (!cfg.GetValueOrDefault("Enable3DSnapshots", "").Equals("true", StringComparison.OrdinalIgnoreCase) ||
                    !cfg.GetValueOrDefault("SnapshotSamplingMode", "").Equals("ExactTime", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Coordinate boxes require enabled ExactTime snapshots.");
                return true;
            }
            catch (Exception e) { error = "Coordinate boxes preflight: " + e.Message; return false; }
        }

        internal static void Start()
        {
            if (Active != null) throw new InvalidOperationException("Coordinate box observer already active.");
            Plan p = ReadPlan(); if (!p.Enabled) return;
            if (Program.Topo == Consts.TerrainAvailable)
                throw new InvalidDataException("CoordinateBoxesV1 currently supports flat-terrain AGL observations only.");
            SnapshotGeometry g = SnapshotGeometry.CaptureFromProgram();
            int frames = checked((int)Math.Round((Program.SnapshotEndSeconds - Program.SnapshotStartSeconds) /
                Program.SnapshotIntervalSeconds, MidpointRounding.AwayFromZero) + 1);
            Active = new Sink(p, g.OriginX, g.OriginY, g.NII * g.DX, g.NJJ * g.DY,
                g.LayerTop[g.NKK], Program.SnapshotStartSeconds, Program.SnapshotIntervalSeconds, frames, ".");
            Active.WriteMetadata(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(ConfigFile))));
        }
        internal static void Record(int frameId, double zAgl, double physicalMassUg, double xsi, double eta)
            => Active?.Add(frameId, zAgl, physicalMassUg, xsi, eta);
        internal static void RecordOrdered(int frameId, double zAgl, double physicalMassUg, double xsi, double eta)
            => Active?.Add(frameId, zAgl, physicalMassUg, xsi, eta, ordered: true);
        // Only called at a global completed-frame barrier, never from a particle callback.
        internal static void Flush(double completedTime, bool exclusive)
            => Active?.Flush(completedTime, exclusive);
        internal static void Complete(bool completed)
        {
            Sink sink = Active; Active = null;
            sink?.Finish(completed);
        }

        private sealed class Buffer
        {
            internal readonly double[] Mass, MassSquared;
            internal readonly long[] Count;
            internal Buffer(int length)
            { Mass = new double[length]; MassSquared = new double[length]; Count = new long[length]; }
        }
        private sealed class Sink
        {
            private readonly Plan P;
            private readonly double X0, Y0, BinX, BinY, First, Interval;
            private readonly double LowestZ, HighestZ;
            private readonly int FrameCount, Entries;
            private readonly string Directory;
            private readonly Dictionary<long, int[]> Candidates = new Dictionary<long, int[]>();
            private readonly ThreadLocal<Buffer> Buffers;
            private Buffer OrderedBuffer;
            private readonly long BufferBytes;
            private long ReservedBytes;
            private int Written;
            private StreamWriter Writer;
            private static long Key(int x, int y) => ((long)x << 32) | (uint)y;
            internal Sink(Plan p, double x0, double y0, double width, double height, double top,
                double first, double interval, int frames, string output)
            {
                // 2026-11-05 [B28-OBS]: independent support sizes diagnose sampling resolution; no physics feedback.
                P = p; X0 = x0; Y0 = y0; BinX = p.Points.Max(pt => pt.Width); BinY = p.Points.Max(pt => pt.Length); First = first; Interval = interval;
                LowestZ = p.Points.Min(pt => pt.Z - pt.Thickness / 2);
                HighestZ = p.Points.Max(pt => pt.Z + pt.Thickness / 2);
                FrameCount = frames; Directory = output;
                if (frames < 1 || !double.IsFinite(first) || !double.IsFinite(interval) || interval <= 0)
                    throw new InvalidDataException("Invalid observation frame schedule.");
                Entries = checked(frames * p.Points.Count);
                BufferBytes = checked((long)Entries * 24 + 256);
                if (BufferBytes > p.MemoryCapBytes) throw new InvalidDataException("One coordinate-box buffer exceeds the configured memory ceiling.");
                var map = new Dictionary<long, List<int>>();
                for (int n = 0; n < p.Points.Count; n++)
                {
                    Point pt = p.Points[n];
                    if (pt.X - pt.Width / 2 < x0 || pt.X + pt.Width / 2 > x0 + width ||
                        pt.Y - pt.Length / 2 < y0 || pt.Y + pt.Length / 2 > y0 + height || pt.Z + pt.Thickness / 2 > top)
                        throw new InvalidDataException("Observation box is outside the original domain: " + pt.Id);
                    int loX = (int)Math.Floor((pt.X - pt.Width / 2 - x0) / BinX);
                    int hiX = (int)Math.Floor((pt.X + pt.Width / 2 - x0) / BinX);
                    int loY = (int)Math.Floor((pt.Y - pt.Length / 2 - y0) / BinY);
                    int hiY = (int)Math.Floor((pt.Y + pt.Length / 2 - y0) / BinY);
                    for (int i = loX; i <= hiX; i++) for (int j = loY; j <= hiY; j++)
                    {
                        long key = Key(i, j);
                        if (!map.TryGetValue(key, out var list)) { list = new List<int>(); map.Add(key, list); }
                        list.Add(n);
                    }
                }
                foreach (var kv in map) Candidates.Add(kv.Key, kv.Value.ToArray());
                Buffers = new ThreadLocal<Buffer>(AllocateBuffer, true);
                Writer = new StreamWriter(new FileStream(Path.Combine(output, ValuesFile), FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
                Writer.WriteLine("time_s\tpoint_id\tx_m\ty_m\trequested_z_m\tbox_x_m\tbox_y_m\tbox_z_m\tmass_ug\tconcentration_ug_m3\tmixture_percent_reference_rho1p9836\tparticle_count\teffective_weight_count");
                Writer.Flush();
            }
            internal void WriteMetadata(string configHash)
            {
                WriteJson(Path.Combine(Directory, MetadataFile), new { schema = "CoordinateBoxesV1", passive = true,
                    physics_feedback = false, random_draws = 0, operator_kind = "CoordinateCentredFiniteBoxMean",
                    point_value_resolved = false, sample_semantics = "instantaneous particle-state finite-volume sample; not a time average",
                    dimensions_m = new[] { P.Width, P.Length, P.Thickness }, lower_inclusive_upper_exclusive = true,
                    coordinate_count = P.Points.Count, frame_count = FrameCount, first_time_s = First, interval_s = Interval,
                    coordinate_config_sha256 = configHash, memory_ceiling_bytes = P.MemoryCapBytes, bytes_per_worker = BufferBytes,
                    points = P.Points.Select(pt => new { id = pt.Id, x_m = pt.X, y_m = pt.Y, z_m = pt.Z,
                        box_x_m = pt.Width, box_y_m = pt.Length, box_z_m = pt.Thickness }),
                    measured_gas_density_reference_kg_m3 = 1.9836,
                    count_warning = "Counts diagnose sampling support. Dense particles are deterministic quadrature, not independent random observations.",
                    old_grid_and_thin_outputs_retained = true });
            }
            private Buffer AllocateBuffer()
            {
                long reserved = Interlocked.Add(ref ReservedBytes, BufferBytes);
                if (reserved > P.MemoryCapBytes)
                { Interlocked.Add(ref ReservedBytes, -BufferBytes); throw new InvalidOperationException("Coordinate-box memory ceiling reached. No samples were silently dropped."); }
                return new Buffer(Entries);
            }
            internal void Add(int frame, double z, double mass, double xsi, double eta, bool ordered = false)
            {
                if (frame < 1 || frame > FrameCount || !double.IsFinite(z) || !double.IsFinite(mass) || mass <= 0 ||
                    !double.IsFinite(xsi) || !double.IsFinite(eta)) return;
                if (frame <= Volatile.Read(ref Written)) throw new InvalidOperationException("Observation callback arrived after its global frame barrier.");
                // Exact rejection outside the union of all requested vertical supports.
                // Individual box predicates and every accepted addition remain unchanged.
                if (z < LowestZ || z >= HighestZ) return;
                int ix = (int)Math.Floor(xsi / BinX), iy = (int)Math.Floor(eta / BinY);
                if (!Candidates.TryGetValue(Key(ix, iy), out int[] candidates)) return;
                double x = X0 + xsi, y = Y0 + eta;
                Buffer buffer = null;
                foreach (int n in candidates)
                {
                    Point pt = P.Points[n];
                    if (x < pt.X - pt.Width / 2 || x >= pt.X + pt.Width / 2 ||
                        y < pt.Y - pt.Length / 2 || y >= pt.Y + pt.Length / 2 ||
                        z < pt.Z - pt.Thickness / 2 || z >= pt.Z + pt.Thickness / 2) continue;
                    // The synchronized frame barrier permits only one ordered
                    // producer, even when its worker thread changes between frames.
                    buffer ??= ordered ? (OrderedBuffer ??= AllocateBuffer()) : Buffers.Value;
                    int at = (frame - 1) * P.Points.Count + n;
                    buffer.Mass[at] += mass; buffer.MassSquared[at] += mass * mass; buffer.Count[at]++;
                }
            }
            internal (double Mass, double Squared, long Count) Total(int frame, int point)
            {
                int at = (frame - 1) * P.Points.Count + point;
                KahanSum mass = default, squared = default; long count = 0;
                foreach (Buffer b in Buffers.Values) { mass.Add(b.Mass[at]); squared.Add(b.MassSquared[at]); count += b.Count[at]; }
                if (OrderedBuffer != null) { mass.Add(OrderedBuffer.Mass[at]); squared.Add(OrderedBuffer.MassSquared[at]); count += OrderedBuffer.Count[at]; }
                return (mass.Value, squared.Value, count);
            }
            internal void Flush(double time, bool exclusive)
            {
                while (Written < FrameCount)
                {
                    double sample = First + Written * Interval;
                    if (exclusive ? sample >= time - 1e-9 : sample > time + 1e-9) break;
                    for (int n = 0; n < P.Points.Count; n++)
                    {
                        Point pt = P.Points[n]; var sum = Total(Written + 1, n);
                        double volume = pt.Width * pt.Length * pt.Thickness;
                        double c = sum.Mass / volume, effective = sum.Squared > 0 ? sum.Mass * sum.Mass / sum.Squared : 0;
                        Writer.WriteLine(string.Join("\t", new[] { F(sample), pt.Id, F(pt.X), F(pt.Y), F(pt.Z),
                            F(pt.Width), F(pt.Length), F(pt.Thickness), F(sum.Mass), F(c), F(c / 1.9836e9 * 100),
                            sum.Count.ToString(CultureInfo.InvariantCulture), F(effective) }));
                    }
                    Written++;
                }
                Writer.Flush();
            }
            internal void Finish(bool complete)
            {
                if (complete) Flush(First + (FrameCount - 1) * Interval, false);
                Writer.Dispose(); Writer = null;
                WriteJson(Path.Combine(Directory, SummaryFile), new { completed = complete, frames = Written,
                    last_time_s = Written > 0 ? (double?)(First + (Written - 1) * Interval) : null,
                    coordinates = P.Points.Count, allocated_worker_buffers = Buffers.Values.Count + (OrderedBuffer == null ? 0 : 1),
                    allocated_bytes = ReservedBytes, point_value_resolved = false,
                    incomplete_contributions_not_emitted = !complete,
                    nonoverlapping_sensor_boxes_do_not_form_a_global_mass_ledger = true });
                Buffers.Dispose();
            }
        }
        private static string F(double v) => v.ToString("G17", CultureInfo.InvariantCulture);
        private static void WriteJson(string file, object value)
        {
            using var stream = new FileStream(file, FileMode.CreateNew);
            JsonSerializer.Serialize(stream, value, new JsonSerializerOptions { WriteIndented = true });
        }

        // 2026-11-05 [B28-OBS]: independent tests of coordinates, mass, concurrency and failure handling.
        internal static bool TryHandleCommand(string[] args, out int exitCode)
        {
            exitCode = 0;
            if (args.Length == 0 || !args[0].Equals("coordinate-boxes", StringComparison.OrdinalIgnoreCase)) return false;
            var checks = new List<object>(); string output = args.Length >= 3 ? Path.GetFullPath(args[2]) : ".";
            void Check(string name, bool ok) { checks.Add(new { name, passed = ok }); if (!ok) throw new InvalidOperationException(name); }
            try
            {
                if (args.Length != 3 || args[1] != "selftest") throw new ArgumentException("Usage: GRAL.exe coordinate-boxes selftest <new-output-dir>");
                System.IO.Directory.CreateDirectory(output);
                string json = "{\"schema\":\"CoordinateBoxesV1\",\"enabled\":true,\"box_size_x_m\":2,\"box_size_y_m\":2,\"box_size_z_m\":0.2,\"points\":[{\"id\":\"A\",\"x_m\":-1,\"y_m\":-1,\"z_m\":0.4},{\"id\":\"alias\",\"x_m\":-1,\"y_m\":-1,\"z_m\":0.4},{\"id\":\"upper\",\"x_m\":-1,\"y_m\":-1,\"z_m\":2.4}]}";
                Plan plan = Parse(json);
                Check("enabled and all heights retained", plan.Enabled && plan.Points.Count == 3);
                Check("disabled requires no physical model", !Parse("{\"schema\":\"CoordinateBoxesV1\",\"enabled\":false}").Enabled);
                foreach (var test in new[] { ("duplicate IDs", json.Replace("alias", "A")), ("unknown key", json.Replace("\"points\"", "\"typo\"")),
                    ("negative thickness", json.Replace("\"box_size_z_m\":0.2", "\"box_size_z_m\":-0.2")),
                    ("box extends below ground", json.Replace("\"z_m\":0.4", "\"z_m\":0.01")) })
                {
                    bool rejected = false; try { Parse(test.Item2); } catch { rejected = true; }
                    Check("reject " + test.Item1, rejected);
                }
                string path = Path.Combine(output, "box"); System.IO.Directory.CreateDirectory(path);
                var sink = new Sink(plan, -4, -4, 8, 8, 10, .2, .2, 3, path);
                sink.Add(1, .4, 1000, 3, 3); // world(-1,-1) inside centre
                sink.Add(1, .4 - .1, 2000, 2, 2); // lower x/y/z inclusive
                sink.Add(1, .5, 9000, 3, 3); // upper z excluded
                sink.Add(1, .4, 9000, 4, 3); // upper x excluded
                sink.Add(1, .4, 9000, 3, 4); // upper y excluded
                sink.Add(1, 2.4, 7000, 3, 3);
                Check("physical origin and half-open support", sink.Total(1, 0).Mass == 3000 && sink.Total(1, 0).Count == 2);
                Check("duplicate physical coordinate gives exact same values", sink.Total(1, 0) == sink.Total(1, 1));
                Check("independent measurement height", sink.Total(1, 2).Mass == 7000 && sink.Total(1, 2).Count == 1);
                sink.Add(0, .4, 1000, 3, 3); sink.Add(4, .4, 1000, 3, 3); sink.Add(1, double.NaN, 1000, 3, 3);
                Check("invalid frames and nonfinite state ignored", sink.Total(1, 0).Mass == 3000);
                Parallel.For(0, 8, worker => { for (int j = 0; j < 64; j++) sink.Add(2, .4, 1000, 3, 3); });
                Check("parallel worker sums preserved", sink.Total(2, 0).Mass == 512000 && sink.Total(2, 0).Count == 512);
                sink.Flush(.4, true);
                // Windows readers must permit the still-open observation writer's access.
                using (var shared = new StreamReader(new FileStream(Path.Combine(path, ValuesFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                    Check("exclusive barrier writes one frame", shared.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 4);
                bool late = false; try { sink.Add(1, .4, 1, 3, 3); } catch (InvalidOperationException) { late = true; }
                Check("late callback rejected", late);
                sink.Flush(.4, false); sink.Finish(true);
                var lines = File.ReadAllLines(Path.Combine(path, ValuesFile));
                Check("all frames including zero-support written", lines.Length == 10);
                var first = lines[1].Split('\t');
                Check("finite-box concentration normalization", Math.Abs(double.Parse(first[9], CultureInfo.InvariantCulture) - 3000 / .8) < 1e-10);
                Check("last empty frame is explicit zero", double.Parse(lines[7].Split('\t')[9], CultureInfo.InvariantCulture) == 0);
                using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, SummaryFile)));
                Check("declared finite-volume observation", !summary.RootElement.GetProperty("point_value_resolved").GetBoolean());
                string partialPath = Path.Combine(output, "partial"); System.IO.Directory.CreateDirectory(partialPath);
                var partial = new Sink(plan, -4, -4, 8, 8, 10, .2, .2, 3, partialPath);
                partial.Add(1, .4, 1, 3, 3); partial.Finish(false);
                Check("abort does not emit incomplete particle-coverage frames", File.ReadAllLines(Path.Combine(partialPath, ValuesFile)).Length == 1);
                bool outside = false; try { new Sink(plan, 0, 0, 8, 8, 10, .2, .2, 3, output); } catch (InvalidDataException) { outside = true; }
                Check("outside original domain rejected", outside);
                Plan multi = Parse(json.Replace("\"id\":\"A\"", "\"id\":\"A\",\"box_size_x_m\":4,\"box_size_y_m\":4"));
                string multiPath = Path.Combine(output, "multiple-supports"); System.IO.Directory.CreateDirectory(multiPath);
                var multiSink = new Sink(multi, -4, -4, 8, 8, 10, .2, .2, 1, multiPath);
                multiSink.Add(1, .4, 1000, 4.5, 3); // world x=.5: inside wide A, outside narrow alias
                Check("support sizes select independent volumes", multiSink.Total(1, 0).Mass == 1000 && multiSink.Total(1, 1).Mass == 0);
                multiSink.Finish(true);
                Check("per-point support uses its own volume", Math.Abs(double.Parse(File.ReadAllLines(Path.Combine(multiPath, ValuesFile))[1].Split('\t')[9], CultureInfo.InvariantCulture) - 1000 / 3.2) < 1e-10);
                // Exercise the actual shared snapshot callbacks, including the neutral generic path.
                string priorDirectory = System.IO.Directory.GetCurrentDirectory();
                try
                {
                    foreach (bool enabled in new[] { false, true })
                    {
                        string integration = Path.Combine(output, enabled ? "integration-on" : "integration-off");
                        System.IO.Directory.CreateDirectory(integration); System.IO.Directory.SetCurrentDirectory(integration);
                        File.WriteAllText(ConfigFile, enabled ? json : "{\"schema\":\"CoordinateBoxesV1\",\"enabled\":false}");
                        File.WriteAllText("GRAL_3D_Snapshots.txt", "Enable3DSnapshots=true\nSnapshotSamplingMode=ExactTime\n");
                        Check("generic-path preflight " + enabled, TryValidateBeforeAnyOutput(out _));
                        Program.GasBuoyancyMode = 0; Program.TAUS = 300; Program.GridVolume = 1;
                        Program.NII = 4; Program.NJJ = 4; Program.NKK_Transient = 2;
                        Program.DXK = 2; Program.DYK = 2; Program.IKOOAGRAL = -4; Program.JKOOAGRAL = -4;
                        Program.AHK = new float[6][];
                        for (int i = 0; i < 6; i++) Program.AHK[i] = new float[6];
                        Program.HoKartTrans = new[] { 0f, 1f, 10f }; Program.DZK_Trans = new[] { 0f, 1f, 9f };
                        Program.SnapshotStartSeconds = .2; Program.SnapshotEndSeconds = .6; Program.SnapshotIntervalSeconds = .2;
                        Program.SnapshotIncludeInitialFrame = false; Program.SnapshotOutputDir = "snapshots";
                        Program.SnapshotOutputFormat = "CompactSeries"; Program.SnapshotAccumulatorMemoryMB = 16;
                        Program.SnapshotWriterQueueCapacity = 2; Program.pOptions.MaxDegreeOfParallelism = 1;
                        ExactTimeSnapshotManager.Start();
                        ExactTimeSnapshotManager.RecordParticle(.2, .4f, 0, 1000.0 / 300, 3, 3);
                        ExactTimeSnapshotManager.RecordDeterministicFrame(.4, new[] {
                            new ExactTimeParticleRecord(1, .4f, 0, 1000.0 / 300, 3, 3),
                            new ExactTimeParticleRecord(2, 2.4f, 0, 2000.0 / 300, 3, 3) });
                        ExactTimeSnapshotManager.FlushFramesThrough(.2);
                        ExactTimeSnapshotManager.FlushFramesThrough(.6);
                        ExactTimeSnapshotManager.CompleteAndWait();
                        Check("disabled produces no box output " + enabled, File.Exists(ValuesFile) == enabled);
                        if (enabled)
                        {
                            string[] data = File.ReadAllLines(ValuesFile);
                            Check("shared callbacks produce all point/frame rows", data.Length == 10);
                            Check("neutral generic record captured at actual height", double.Parse(data[1].Split('\t')[8], CultureInfo.InvariantCulture) == 1000);
                            Check("deterministic record captured at upper actual height", double.Parse(data[6].Split('\t')[8], CultureInfo.InvariantCulture) == 2000);
                        }
                    }
                    string off = Path.Combine(output, "integration-off", "snapshots");
                    string on = Path.Combine(output, "integration-on", "snapshots");
                    foreach (string f in System.IO.Directory.GetFiles(Path.Combine(off, "frames")))
                        Check("passive Compact bytes " + Path.GetFileName(f), File.ReadAllBytes(f).SequenceEqual(File.ReadAllBytes(Path.Combine(on, "frames", Path.GetFileName(f)))));
                    Check("passive geometry bytes", File.ReadAllBytes(Path.Combine(off, "geometry.g3dgeo")).SequenceEqual(File.ReadAllBytes(Path.Combine(on, "geometry.g3dgeo"))));
                }
                finally { System.IO.Directory.SetCurrentDirectory(priorDirectory); }
                WriteJson(Path.Combine(output, "RESULT.json"), new { status = "PASS", checks, physics_tests = false, scientific_status = "NOT_VALIDATED" });
                Console.WriteLine("Coordinate box observation self-test passed: " + checks.Count + " checks.");
            }
            catch (Exception ex)
            {
                exitCode = 1;
                System.IO.Directory.CreateDirectory(output);
                WriteJson(Path.Combine(output, "RESULT.json"), new { status = "FAIL", checks, error = ex.ToString() });
                Console.Error.WriteLine(ex.Message);
            }
            return true;
        }
    }
}
