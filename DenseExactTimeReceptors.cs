using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace GRAL_2001
{
    /// <summary>
    /// Lee et al. (2007), equations (21)-(23), used strictly as an ExactTime
    /// observation operator.  Particle trajectories, dense-column state and
    /// random-number streams never depend on the state held by this class.
    /// </summary>
    internal static class DenseExactTimeReceptors
    {
        internal const string OutputFileName = "Receptor_ExactTime.tsv";
        private const double MinimumVarianceSquareMetres = 1e-12;
        private const double SqrtTwoPi = 2.5066282746310005024;
        private const double TwoPi = 6.2831853071795864769;

        private static double[] Sigma2X = Array.Empty<double>();
        private static double[] Sigma2Y = Array.Empty<double>();
        private static double[] Sigma2Z = Array.Empty<double>();
        private static int[] OrderedSourceGroups = Array.Empty<int>();
        private static Dictionary<int, int> SourceGroupIndices = new Dictionary<int, int>();
        private static StreamWriter OutputWriter;
        private static bool Initialized;

        internal readonly struct ParticlePuffSample
        {
            internal ParticlePuffSample(
                int particleId,
                int sourceGroup,
                double mass,
                double x,
                double y,
                double heightAboveGround,
                double sigma2X,
                double sigma2Y,
                double sigma2Z)
            {
                ParticleId = particleId;
                SourceGroup = sourceGroup;
                Mass = mass;
                X = x;
                Y = y;
                HeightAboveGround = heightAboveGround;
                Sigma2X = sigma2X;
                Sigma2Y = sigma2Y;
                Sigma2Z = sigma2Z;
            }

            internal int ParticleId { get; }
            internal int SourceGroup { get; }
            internal double Mass { get; }
            internal double X { get; }
            internal double Y { get; }
            internal double HeightAboveGround { get; }
            internal double Sigma2X { get; }
            internal double Sigma2Y { get; }
            internal double Sigma2Z { get; }
        }

        internal static void Initialize(int particleCapacity)
        {
            if (Program.DenseReceptorSamplingMode !=
                Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime)
                return;
            if (Initialized)
                throw new InvalidOperationException("ParticlePuff ExactTime observation operator was initialized twice.");
            if (particleCapacity < 1)
                throw new ArgumentOutOfRangeException(nameof(particleCapacity));
            if (!Program.ReceptorsAvailable || Program.ReceptorNumber < 1)
                throw new InvalidOperationException(
                    "DenseReceptorSamplingMode=ParticlePuffExactTime requires at least one receptor in Receptor.dat.");
            if (Program.ReceptorX == null || Program.ReceptorY == null || Program.ReceptorPhysicalZ == null ||
                Program.ReceptorX.Length <= Program.ReceptorNumber ||
                Program.ReceptorY.Length <= Program.ReceptorNumber ||
                Program.ReceptorPhysicalZ.Length <= Program.ReceptorNumber)
                throw new InvalidOperationException("ParticlePuff receptor coordinate arrays are unavailable.");
            for (int receptor = 1; receptor <= Program.ReceptorNumber; receptor++)
            {
                if (!double.IsFinite(Program.ReceptorX[receptor]) ||
                    !double.IsFinite(Program.ReceptorY[receptor]) ||
                    !float.IsFinite(Program.ReceptorPhysicalZ[receptor]) ||
                    Program.ReceptorPhysicalZ[receptor] < 0f)
                    throw new InvalidDataException(
                        $"ParticlePuff receptor {receptor} has a non-finite or negative physical coordinate.");
            }

            OrderedSourceGroups = Program.SourceGroups.Distinct().OrderBy(group => group).ToArray();
            if (OrderedSourceGroups.Length == 0)
                throw new InvalidOperationException("ParticlePuff ExactTime output has no configured source groups.");
            SourceGroupIndices = new Dictionary<int, int>(OrderedSourceGroups.Length);
            for (int index = 0; index < OrderedSourceGroups.Length; index++)
                SourceGroupIndices.Add(OrderedSourceGroups[index], index);

            Sigma2X = new double[particleCapacity + 1];
            Sigma2Y = new double[particleCapacity + 1];
            Sigma2Z = new double[particleCapacity + 1];

            string outputPath = Path.Combine(Environment.CurrentDirectory, OutputFileName);
            FileStream stream = new FileStream(
                outputPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                65536,
                FileOptions.SequentialScan);
            OutputWriter = new StreamWriter(stream, new UTF8Encoding(false), 65536);
            OutputWriter.WriteLine(
                "time_s\treceptor_id\treceptor_name\tsource_group\tconcentration_kg_m3\tconcentration_ug_m3");
            OutputWriter.Flush();
            Initialized = true;
        }

        /// <summary>
        /// Advances equation (21) with local variances and dissipation.  Each
        /// particle writes only its own slots, so fixed logical partitions may
        /// call this concurrently without a reduction or a lock.
        /// </summary>
        internal static void AdvanceParticle(
            int particleId,
            double ageAtStepStart,
            double timeStep,
            double varianceX,
            double varianceY,
            double varianceZ,
            double dissipation)
        {
            if (Program.DenseReceptorSamplingMode !=
                Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime)
                return;
            EnsureParticleSlot(particleId);

            Sigma2X[particleId] = AdvanceVarianceComponent(
                Sigma2X[particleId], ageAtStepStart, timeStep, varianceX, Program.C0x, dissipation);
            Sigma2Y[particleId] = AdvanceVarianceComponent(
                Sigma2Y[particleId], ageAtStepStart, timeStep, varianceY, Program.C0x, dissipation);
            Sigma2Z[particleId] = AdvanceVarianceComponent(
                Sigma2Z[particleId], ageAtStepStart, timeStep, varianceZ, Program.C0z, dissipation);
        }

        internal static ParticlePuffSample CreateSample(
            int particleId,
            int sourceGroup,
            double mass,
            double x,
            double y,
            double heightAboveGround)
        {
            EnsureParticleSlot(particleId);
            return new ParticlePuffSample(
                particleId,
                sourceGroup,
                mass,
                x,
                y,
                Math.Max(0.0, heightAboveGround),
                Sigma2X[particleId],
                Sigma2Y[particleId],
                Sigma2Z[particleId]);
        }

        /// <summary>
        /// Writes one immutable frame in receptor/source-group order and returns
        /// the SHA-256 of the exact sorted binary frame values.
        /// </summary>
        internal static string RecordFrame(double timeSeconds, IReadOnlyList<ParticlePuffSample> samples)
        {
            if (Program.DenseReceptorSamplingMode !=
                Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime)
                return string.Empty;
            if (!Initialized || OutputWriter == null)
                throw new InvalidOperationException("ParticlePuff ExactTime observation operator is not initialized.");
            if (!double.IsFinite(timeSeconds))
                throw new ArgumentOutOfRangeException(nameof(timeSeconds));

            KahanSum[,] sums = new KahanSum[Program.ReceptorNumber + 1, OrderedSourceGroups.Length];
            int previousParticleId = 0;
            for (int sampleIndex = 0; sampleIndex < samples.Count; sampleIndex++)
            {
                ParticlePuffSample sample = samples[sampleIndex];
                if (sample.ParticleId <= previousParticleId)
                    throw new InvalidDataException("ParticlePuff frame samples must be ordered by increasing particle ID.");
                previousParticleId = sample.ParticleId;
                if (!(sample.Mass > 0.0))
                    continue;
                if (!SourceGroupIndices.TryGetValue(sample.SourceGroup, out int sourceGroupIndex))
                    throw new InvalidDataException(
                        $"Particle {sample.ParticleId} uses unknown source group {sample.SourceGroup}.");

                for (int receptor = 1; receptor <= Program.ReceptorNumber; receptor++)
                {
                    double concentration = EvaluateParticlePuffConcentration(
                        sample.Mass,
                        Program.ReceptorX[receptor],
                        Program.ReceptorY[receptor],
                        Program.ReceptorPhysicalZ[receptor],
                        sample.X,
                        sample.Y,
                        sample.HeightAboveGround,
                        sample.Sigma2X,
                        sample.Sigma2Y,
                        sample.Sigma2Z);
                    sums[receptor, sourceGroupIndex].Add(concentration);
                }
            }

            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> hashRecord = stackalloc byte[24];
            for (int receptor = 1; receptor <= Program.ReceptorNumber; receptor++)
            {
                string receptorName = ReceptorName(receptor);
                for (int sourceGroupIndex = 0; sourceGroupIndex < OrderedSourceGroups.Length; sourceGroupIndex++)
                {
                    int sourceGroup = OrderedSourceGroups[sourceGroupIndex];
                    double concentrationKgM3 = sums[receptor, sourceGroupIndex].Value;
                    if (!double.IsFinite(concentrationKgM3) || concentrationKgM3 < 0.0)
                        throw new InvalidDataException(
                            $"ParticlePuff produced invalid concentration at receptor {receptor}, source group {sourceGroup}.");

                    BinaryPrimitives.WriteInt64LittleEndian(
                        hashRecord.Slice(0, 8), BitConverter.DoubleToInt64Bits(timeSeconds));
                    BinaryPrimitives.WriteInt32LittleEndian(hashRecord.Slice(8, 4), receptor);
                    BinaryPrimitives.WriteInt32LittleEndian(hashRecord.Slice(12, 4), sourceGroup);
                    BinaryPrimitives.WriteInt64LittleEndian(
                        hashRecord.Slice(16, 8), BitConverter.DoubleToInt64Bits(concentrationKgM3));
                    hash.AppendData(hashRecord);

                    OutputWriter.Write(timeSeconds.ToString("G17", CultureInfo.InvariantCulture));
                    OutputWriter.Write('\t');
                    OutputWriter.Write(receptor.ToString(CultureInfo.InvariantCulture));
                    OutputWriter.Write('\t');
                    OutputWriter.Write(receptorName);
                    OutputWriter.Write('\t');
                    OutputWriter.Write(sourceGroup.ToString(CultureInfo.InvariantCulture));
                    OutputWriter.Write('\t');
                    OutputWriter.Write(concentrationKgM3.ToString("G17", CultureInfo.InvariantCulture));
                    OutputWriter.Write('\t');
                    OutputWriter.Write((concentrationKgM3 * 1e9).ToString("G17", CultureInfo.InvariantCulture));
                    OutputWriter.WriteLine();
                }
            }
            OutputWriter.Flush();
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }

        internal static void Complete()
        {
            OutputWriter?.Flush();
            OutputWriter?.Dispose();
            OutputWriter = null;
            Sigma2X = Array.Empty<double>();
            Sigma2Y = Array.Empty<double>();
            Sigma2Z = Array.Empty<double>();
            OrderedSourceGroups = Array.Empty<int>();
            SourceGroupIndices = new Dictionary<int, int>();
            Initialized = false;
        }

        internal static void Abort()
        {
            Complete();
        }

        internal static double AdvanceVarianceComponent(
            double currentSigma2,
            double ageAtStepStart,
            double timeStep,
            double turbulenceVariance,
            double lagrangianConstant,
            double dissipation)
        {
            if (!double.IsFinite(currentSigma2) || currentSigma2 < 0.0 ||
                !double.IsFinite(ageAtStepStart) || ageAtStepStart < 0.0 ||
                !double.IsFinite(timeStep) || timeStep <= 0.0 ||
                !double.IsFinite(turbulenceVariance) || turbulenceVariance < 0.0 ||
                !double.IsFinite(lagrangianConstant) || lagrangianConstant <= 0.0 ||
                !double.IsFinite(dissipation) || dissipation <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(currentSigma2), "ParticlePuff variance inputs are invalid.");
            if (turbulenceVariance == 0.0)
                return currentSigma2;

            double lagrangianTimeScale = 2.0 * turbulenceVariance /
                (lagrangianConstant * dissipation);
            if (!double.IsFinite(lagrangianTimeScale) || lagrangianTimeScale <= 0.0)
                throw new InvalidOperationException("ParticlePuff Lagrangian time scale is invalid.");
            double midpointAgeRatio = (ageAtStepStart + 0.5 * timeStep) / lagrangianTimeScale;
            double memoryFactor = OneMinusExpNegative(midpointAgeRatio);
            double increment = 2.0 * turbulenceVariance * lagrangianTimeScale * timeStep * memoryFactor;
            double next = currentSigma2 + increment;
            if (!double.IsFinite(next) || next < currentSigma2)
                throw new InvalidOperationException("ParticlePuff variance increment is invalid.");
            return next;
        }

        internal static double EvaluateParticlePuffConcentration(
            double particleMass,
            double receptorX,
            double receptorY,
            double receptorHeightAboveGround,
            double particleX,
            double particleY,
            double particleHeightAboveGround,
            double sigma2X,
            double sigma2Y,
            double sigma2Z)
        {
            if (!double.IsFinite(particleMass) || particleMass < 0.0 ||
                !double.IsFinite(receptorX) || !double.IsFinite(receptorY) ||
                !double.IsFinite(receptorHeightAboveGround) || receptorHeightAboveGround < 0.0 ||
                !double.IsFinite(particleX) || !double.IsFinite(particleY) ||
                !double.IsFinite(particleHeightAboveGround) || particleHeightAboveGround < 0.0 ||
                !double.IsFinite(sigma2X) || sigma2X < 0.0 ||
                !double.IsFinite(sigma2Y) || sigma2Y < 0.0 ||
                !double.IsFinite(sigma2Z) || sigma2Z < 0.0)
                throw new ArgumentOutOfRangeException(nameof(particleMass), "ParticlePuff kernel inputs are invalid.");
            if (particleMass == 0.0)
                return 0.0;

            double effectiveSigma2X = Math.Max(MinimumVarianceSquareMetres, sigma2X);
            double effectiveSigma2Y = Math.Max(MinimumVarianceSquareMetres, sigma2Y);
            double effectiveSigma2Z = Math.Max(MinimumVarianceSquareMetres, sigma2Z);
            double horizontalExponent =
                -Square(receptorX - particleX) / (2.0 * effectiveSigma2X) -
                Square(receptorY - particleY) / (2.0 * effectiveSigma2Y);
            if (horizontalExponent < -745.0)
                return 0.0;

            double sigmaX = Math.Sqrt(effectiveSigma2X);
            double sigmaY = Math.Sqrt(effectiveSigma2Y);
            double horizontal = Math.Exp(horizontalExponent) / (TwoPi * sigmaX * sigmaY);
            double vertical = EvaluateGroundImageVerticalDensity(
                receptorHeightAboveGround,
                particleHeightAboveGround,
                effectiveSigma2Z);
            double concentration = particleMass * horizontal * vertical;
            if (!double.IsFinite(concentration) || concentration < 0.0)
                throw new InvalidOperationException("ParticlePuff kernel produced NaN, Infinity or a negative value.");
            return concentration;
        }

        internal static double EvaluateGroundImageVerticalDensity(
            double receptorHeightAboveGround,
            double particleHeightAboveGround,
            double sigma2Z)
        {
            if (!double.IsFinite(receptorHeightAboveGround) || receptorHeightAboveGround < 0.0 ||
                !double.IsFinite(particleHeightAboveGround) || particleHeightAboveGround < 0.0 ||
                !double.IsFinite(sigma2Z) || sigma2Z <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(sigma2Z));
            double sigmaZ = Math.Sqrt(sigma2Z);
            double directExponent = -Square(receptorHeightAboveGround - particleHeightAboveGround) /
                (2.0 * sigma2Z);
            double imageExponent = -Square(receptorHeightAboveGround + particleHeightAboveGround) /
                (2.0 * sigma2Z);
            double direct = directExponent < -745.0 ? 0.0 : Math.Exp(directExponent);
            double image = imageExponent < -745.0 ? 0.0 : Math.Exp(imageExponent);
            return (direct + image) / (SqrtTwoPi * sigmaZ);
        }

        internal static void RunSelfTest()
        {
            double first = AdvanceVarianceComponent(0.0, 0.0, 0.25, 1.2, 3.0, 0.4);
            double second = AdvanceVarianceComponent(first, 0.25, 0.25, 1.2, 3.0, 0.4);
            if (!(first > 0.0) || !(second > first))
                throw new InvalidDataException("ParticlePuff equation (21) did not grow variance monotonically.");

            double zeroVariance = EvaluateParticlePuffConcentration(
                1.0, 2.0, 3.0, 0.5, 2.0, 3.0, 0.5, 0.0, 0.0, 0.0);
            if (!double.IsFinite(zeroVariance) || zeroVariance <= 0.0)
                throw new InvalidDataException("ParticlePuff zero-variance protection failed.");

            double farField = EvaluateParticlePuffConcentration(
                1.0, 1e9, 1e9, 1e9, 0.0, 0.0, 0.1, 1.0, 1.0, 1.0);
            if (farField != 0.0)
                throw new InvalidDataException("ParticlePuff far-field underflow protection failed.");

            const double particleHeight = 0.7;
            const double sigma2Z = 0.36;
            double atGround = EvaluateGroundImageVerticalDensity(0.0, particleHeight, sigma2Z);
            double oneImageAtGround = Math.Exp(-Square(particleHeight) / (2.0 * sigma2Z)) /
                (SqrtTwoPi * Math.Sqrt(sigma2Z));
            AssertNear(2.0 * oneImageAtGround, atGround, 1e-14, "ParticlePuff ground image");

            // Equations (22)-(23) factor into three normalized one-dimensional
            // kernels.  Numerical quadrature verifies that their product carries
            // exactly one particle mass over x,y in R and z in [0,infinity).
            double integralX = IntegrateNormal(-8.0, 8.0, 0.2, 1.0, 16000);
            double integralY = IntegrateNormal(-8.8, 8.8, -0.3, 1.21, 16000);
            double integralZ = IntegrateVerticalImage(0.0, 8.0, particleHeight, sigma2Z, 16000);
            AssertNear(1.0, integralX * integralY * integralZ, 2e-12, "ParticlePuff normalized mass");

            double sourceX = 2.0;
            double sourceMass = 4.0;
            uint rngProbe = 123456789u;
            _ = EvaluateParticlePuffConcentration(
                sourceMass, 2.5, 3.5, 0.5, sourceX, 3.0, 0.6, 0.4, 0.5, 0.3);
            if (sourceX != 2.0 || sourceMass != 4.0 || rngProbe != 123456789u)
                throw new InvalidDataException("ParticlePuff observation changed physical or random-number state.");

            RunFrameOutputSelfTest();
        }

        private static void RunFrameOutputSelfTest()
        {
            string originalDirectory = Environment.CurrentDirectory;
            string temporaryDirectory = Path.Combine(
                Path.GetTempPath(), "gral-dense-gas-selftest-" + Guid.NewGuid().ToString("N"));
            Program.DenseReceptorSamplingModeKind savedMode = Program.DenseReceptorSamplingMode;
            bool savedReceptorsAvailable = Program.ReceptorsAvailable;
            int savedReceptorNumber = Program.ReceptorNumber;
            double[] savedReceptorX = Program.ReceptorX;
            double[] savedReceptorY = Program.ReceptorY;
            float[] savedReceptorZ = Program.ReceptorZ;
            float[] savedReceptorPhysicalZ = Program.ReceptorPhysicalZ;
            List<string> savedReceptorNames = Program.ReceptorName;
            List<int> savedSourceGroups = Program.SourceGroups;
            float savedC0x = Program.C0x;
            float savedC0z = Program.C0z;
            try
            {
                Directory.CreateDirectory(temporaryDirectory);
                Environment.CurrentDirectory = temporaryDirectory;
                Program.DenseReceptorSamplingMode =
                    Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime;
                Program.ReceptorsAvailable = true;
                Program.ReceptorNumber = 1;
                Program.ReceptorX = new[] { 0.0, 1.0 };
                Program.ReceptorY = new[] { 0.0, 2.0 };
                Program.ReceptorZ = new[] { 0f, 0.5f };
                Program.ReceptorPhysicalZ = new[] { 0f, 0.4f };
                Program.ReceptorName = new List<string> { "R1" };
                Program.SourceGroups = new List<int> { 7 };
                Program.C0x = 3f;
                Program.C0z = 4f;

                Initialize(2);
                AdvanceParticle(1, 0.0, 0.25, 1.0, 0.8, 0.6, 0.4);
                ParticlePuffSample sample = CreateSample(1, 7, 2.0, 1.0, 2.0, 0.5);
                string hash = RecordFrame(1.0, new[] { sample });
                if (hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character)))
                    throw new InvalidDataException("ParticlePuff receptor-frame SHA-256 is invalid.");
                if (sample.Mass != 2.0 || sample.X != 1.0 || sample.Y != 2.0 ||
                    sample.HeightAboveGround != 0.5)
                    throw new InvalidDataException("ParticlePuff frame output mutated its physical input sample.");
                Complete();

                string[] lines = File.ReadAllLines(OutputFileName);
                if (lines.Length != 2 ||
                    lines[0] != "time_s\treceptor_id\treceptor_name\tsource_group\tconcentration_kg_m3\tconcentration_ug_m3")
                    throw new InvalidDataException("ParticlePuff ExactTime TSV structure is invalid.");
                string[] values = lines[1].Split('\t');
                if (values.Length != 6 || values[0] != "1" || values[1] != "1" ||
                    values[2] != "R1" || values[3] != "7")
                    throw new InvalidDataException("ParticlePuff ExactTime TSV ordering is invalid.");
                double kgM3 = double.Parse(values[4], CultureInfo.InvariantCulture);
                double ugM3 = double.Parse(values[5], CultureInfo.InvariantCulture);
                AssertNear(kgM3 * 1e9, ugM3, Math.Abs(ugM3) * 1e-14, "ParticlePuff output units");

                bool overwriteBlocked = false;
                try
                {
                    Initialize(2);
                }
                catch (IOException)
                {
                    overwriteBlocked = true;
                }
                if (!overwriteBlocked)
                    throw new InvalidDataException("ParticlePuff did not protect a non-empty output directory.");
            }
            finally
            {
                Complete();
                Environment.CurrentDirectory = originalDirectory;
                Program.DenseReceptorSamplingMode = savedMode;
                Program.ReceptorsAvailable = savedReceptorsAvailable;
                Program.ReceptorNumber = savedReceptorNumber;
                Program.ReceptorX = savedReceptorX;
                Program.ReceptorY = savedReceptorY;
                Program.ReceptorZ = savedReceptorZ;
                Program.ReceptorPhysicalZ = savedReceptorPhysicalZ;
                Program.ReceptorName = savedReceptorNames;
                Program.SourceGroups = savedSourceGroups;
                Program.C0x = savedC0x;
                Program.C0z = savedC0z;
                if (Directory.Exists(temporaryDirectory))
                    Directory.Delete(temporaryDirectory, recursive: true);
            }
        }

        private static double IntegrateNormal(
            double lower,
            double upper,
            double mean,
            double variance,
            int intervals)
        {
            double width = (upper - lower) / intervals;
            KahanSum sum = default;
            for (int index = 0; index < intervals; index++)
            {
                double x = lower + (index + 0.5) * width;
                sum.Add(Math.Exp(-Square(x - mean) / (2.0 * variance)) /
                    (SqrtTwoPi * Math.Sqrt(variance)));
            }
            return sum.Value * width;
        }

        private static double IntegrateVerticalImage(
            double lower,
            double upper,
            double particleHeight,
            double variance,
            int intervals)
        {
            double width = (upper - lower) / intervals;
            KahanSum sum = default;
            for (int index = 0; index < intervals; index++)
            {
                double z = lower + (index + 0.5) * width;
                sum.Add(EvaluateGroundImageVerticalDensity(z, particleHeight, variance));
            }
            return sum.Value * width;
        }

        private static double OneMinusExpNegative(double value)
        {
            if (!double.IsFinite(value) || value < 0.0)
                throw new ArgumentOutOfRangeException(nameof(value));
            if (value < 1e-5)
            {
                double square = value * value;
                return value - 0.5 * square + square * value / 6.0;
            }
            return 1.0 - Math.Exp(-value);
        }

        private static string ReceptorName(int receptor)
        {
            string name = receptor - 1 < Program.ReceptorName.Count
                ? Program.ReceptorName[receptor - 1]
                : "Rec." + receptor.ToString(CultureInfo.InvariantCulture);
            return (name ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        private static void EnsureParticleSlot(int particleId)
        {
            if (!Initialized || particleId <= 0 || particleId >= Sigma2X.Length)
                throw new InvalidOperationException(
                    $"ParticlePuff state is unavailable for particle {particleId}.");
        }

        private static double Square(double value) => value * value;

        private static void AssertNear(double expected, double actual, double tolerance, string name)
        {
            if (!double.IsFinite(actual) || Math.Abs(expected - actual) > tolerance)
                throw new InvalidDataException($"{name}: expected {expected:G17}, got {actual:G17}.");
        }
    }
}
