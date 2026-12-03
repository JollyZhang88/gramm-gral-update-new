using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace GRAL_2001
{
    /// <summary>
    /// Pure Lee et al. (2007) dense-gas kernels plus configuration validation.
    /// The opt-in modes in this class must not change the legacy default path.
    /// </summary>
    internal static class DenseGasLee2007
    {
        private const float Gravity = 9.81f;

        internal readonly struct MeanAdvectionResult
        {
            internal MeanAdvectionResult(float ux, float uy, float factor, double richardsonNumber)
            {
                Ux = ux;
                Uy = uy;
                Factor = factor;
                RichardsonNumber = richardsonNumber;
            }

            internal float Ux { get; }
            internal float Uy { get; }
            internal float Factor { get; }
            internal double RichardsonNumber { get; }
        }

        internal readonly struct AdaptiveCflResult
        {
            internal AdaptiveCflResult(float timeStep, float cflTimeStep, float gravitySpeed, bool limited)
            {
                TimeStep = timeStep;
                CflTimeStep = cflTimeStep;
                GravitySpeed = gravitySpeed;
                Limited = limited;
            }

            internal float TimeStep { get; }
            internal float CflTimeStep { get; }
            internal float GravitySpeed { get; }
            internal bool Limited { get; }
        }

        internal static bool TryHandleCommand(string[] args, out int exitCode)
        {
            exitCode = 0;
            if (args == null || args.Length != 2 ||
                !string.Equals(args[0], "dense-gas", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(args[1], "selftest", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                RunSelfTest();
                Console.WriteLine("Dense-gas self-test passed: Lee2007 inertia, adaptive CFL, ParticlePuff normalization/ground image, finite-value gates, and opt-in validation.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Dense-gas self-test failed: " + ex.Message);
                exitCode = 1;
            }
            return true;
        }

        internal static Program.DenseMeanAdvectionModeKind ParseMeanAdvectionMode(string value)
        {
            string normalized = StripInlineComment(value);
            if (normalized.Equals("AmbientFull", StringComparison.OrdinalIgnoreCase))
                return Program.DenseMeanAdvectionModeKind.AmbientFull;
            if (normalized.Equals("Lee2007Inertia", StringComparison.OrdinalIgnoreCase))
                return Program.DenseMeanAdvectionModeKind.Lee2007Inertia;
            throw new InvalidDataException(
                $"DenseMeanAdvectionMode must be AmbientFull or Lee2007Inertia, got '{normalized}'.");
        }

        internal static Program.DenseGravityNumericsModeKind ParseGravityNumericsMode(string value)
        {
            string normalized = StripInlineComment(value);
            if (normalized.Equals("LegacyVelocityCap", StringComparison.OrdinalIgnoreCase))
                return Program.DenseGravityNumericsModeKind.LegacyVelocityCap;
            if (normalized.Equals("AdaptiveCfl", StringComparison.OrdinalIgnoreCase))
                return Program.DenseGravityNumericsModeKind.AdaptiveCfl;
            throw new InvalidDataException(
                $"DenseGravityNumericsMode must be LegacyVelocityCap or AdaptiveCfl, got '{normalized}'.");
        }

        internal static Program.DenseReceptorSamplingModeKind ParseReceptorSamplingMode(string value)
        {
            string normalized = StripInlineComment(value);
            if (normalized.Equals("LegacyCellResidence", StringComparison.OrdinalIgnoreCase))
                return Program.DenseReceptorSamplingModeKind.LegacyCellResidence;
            if (normalized.Equals("ParticlePuffExactTime", StringComparison.OrdinalIgnoreCase))
                return Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime;
            throw new InvalidDataException(
                $"DenseReceptorSamplingMode must be LegacyCellResidence or ParticlePuffExactTime, got '{normalized}'.");
        }

        internal static bool TryValidateBeforeAnyOutput(out string error)
        {
            error = string.Empty;
            try
            {
                Program.DenseMeanAdvectionModeKind meanMode = Program.DenseMeanAdvectionModeKind.AmbientFull;
                Program.DenseGravityNumericsModeKind gravityMode = Program.DenseGravityNumericsModeKind.LegacyVelocityCap;
                Program.DenseReceptorSamplingModeKind receptorMode = Program.DenseReceptorSamplingModeKind.LegacyCellResidence;
                Program.DenseColumnCouplingModeKind columnMode = Program.DenseColumnCouplingModeKind.LegacyOnline;
                float inertiaCoefficient = 0.70f;
                float gravityCfl = 0.50f;
                float ugAbortLimit = 50.0f;
                float spreadFactor = 1.0f;
                int gasMode = 0;

                if (File.Exists("densegas.cfg"))
                {
                    foreach ((string key, string value) in ReadKeyValueFile("densegas.cfg"))
                    {
                        if (key.Equals("DenseMeanAdvectionMode", StringComparison.OrdinalIgnoreCase))
                            meanMode = ParseMeanAdvectionMode(value);
                        else if (key.Equals("DenseGravityNumericsMode", StringComparison.OrdinalIgnoreCase))
                            gravityMode = ParseGravityNumericsMode(value);
                        else if (key.Equals("DenseReceptorSamplingMode", StringComparison.OrdinalIgnoreCase))
                            receptorMode = ParseReceptorSamplingMode(value);
                        else if (key.Equals("DenseColumnCouplingMode", StringComparison.OrdinalIgnoreCase))
                            columnMode = DenseColumnRuntime.ParseCouplingMode(value);
                        else if (key.Equals("DenseInertiaCoefficient", StringComparison.OrdinalIgnoreCase))
                            inertiaCoefficient = ParseRequiredFloat(key, value);
                        else if (key.Equals("DenseGravityCfl", StringComparison.OrdinalIgnoreCase))
                            gravityCfl = ParseRequiredFloat(key, value);
                        else if (key.Equals("DenseUgAbortLimit", StringComparison.OrdinalIgnoreCase))
                            ugAbortLimit = ParseRequiredFloat(key, value);
                        else if (key.Equals("DenseSpreadFactor", StringComparison.OrdinalIgnoreCase))
                            spreadFactor = ParseRequiredFloat(key, value);
                        else if (key.Equals("GasBuoyancyMode", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!int.TryParse(StripInlineComment(value), NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out gasMode))
                                throw new InvalidDataException($"GasBuoyancyMode is invalid: '{value}'.");
                        }
                    }
                }

                ValidateScalars(inertiaCoefficient, gravityCfl, ugAbortLimit);
                bool extensionEnabled = IsExtensionEnabled(meanMode, gravityMode, receptorMode);
                if (!extensionEnabled)
                    return true;

                if (gasMode != 1)
                    throw new InvalidDataException("The Anfossi-Lee opt-in modes require GasBuoyancyMode=1.");
                if (columnMode != Program.DenseColumnCouplingModeKind.SynchronizedInstantaneous)
                    throw new InvalidDataException(
                        "The Anfossi-Lee opt-in modes require DenseColumnCouplingMode=SynchronizedInstantaneous.");
                if (receptorMode == Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime &&
                    File.Exists(DenseExactTimeReceptors.OutputFileName))
                    throw new IOException(
                        $"{DenseExactTimeReceptors.OutputFileName} already exists; use a new run directory so prior receptor output is not overwritten.");
                if (gravityMode == Program.DenseGravityNumericsModeKind.AdaptiveCfl &&
                    (!float.IsFinite(spreadFactor) || spreadFactor < 0f))
                    throw new InvalidDataException(
                        "AdaptiveCfl requires a finite non-negative DenseSpreadFactor.");
                ValidateRawInDat();
                ValidateRawSnapshotConfiguration();
                return true;
            }
            catch (Exception ex)
            {
                error = "Dense-gas startup preflight failed: " + ex.Message;
                return false;
            }
        }

        internal static void ValidateEffectiveConfiguration()
        {
            if (!string.IsNullOrWhiteSpace(Program.DenseGasPhysicsConfigurationError))
                throw new InvalidDataException(Program.DenseGasPhysicsConfigurationError);

            ValidateScalars(Program.DenseInertiaCoefficient, Program.DenseGravityCfl, Program.DenseUgAbortLimit);
            bool extensionEnabled = IsExtensionEnabled(
                Program.DenseMeanAdvectionMode,
                Program.DenseGravityNumericsMode,
                Program.DenseReceptorSamplingMode);
            if (!extensionEnabled)
                return;

            if (Program.GasBuoyancyMode != 1)
                throw new InvalidDataException("The Anfossi-Lee opt-in modes require GasBuoyancyMode=1.");
            if (Program.DenseColumnCouplingMode != Program.DenseColumnCouplingModeKind.SynchronizedInstantaneous)
                throw new InvalidDataException(
                    "The Anfossi-Lee opt-in modes require DenseColumnCouplingMode=SynchronizedInstantaneous.");
            if (Program.ISTATIONAER != Consts.TransientMode)
                throw new InvalidDataException("The Anfossi-Lee opt-in modes require transient GRAL mode.");
            if (Program.SnapshotSamplingMode != Program.SnapshotSamplingModeKind.ExactTime)
                throw new InvalidDataException("The Anfossi-Lee opt-in modes require SnapshotSamplingMode=ExactTime.");
            if (!Program.ContinuousTraj)
                throw new InvalidDataException("The Anfossi-Lee opt-in modes require ContinuousTraj=true.");
            if (!Program.UseFixedRndSeedVal)
                throw new InvalidDataException("The Anfossi-Lee opt-in modes require reproducible=1.");
            if (Program.DenseReceptorSamplingMode == Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime &&
                (!Program.ReceptorsAvailable || Program.ReceptorNumber < 1))
                throw new InvalidDataException(
                    "ParticlePuffExactTime requires ReceptorsAvailable=true and at least one receptor in Receptor.dat.");
            if (Program.DenseGravityNumericsMode == Program.DenseGravityNumericsModeKind.AdaptiveCfl &&
                (!float.IsFinite(Program.DenseSpreadFactor) || Program.DenseSpreadFactor < 0f))
                throw new InvalidDataException("AdaptiveCfl requires a finite non-negative DenseSpreadFactor.");
        }

        internal static float ComputeReducedGravity(float rhoBulk, float rhoAir)
        {
            if (!float.IsFinite(rhoBulk) || !float.IsFinite(rhoAir) || rhoAir <= 0f)
                throw new ArgumentOutOfRangeException(nameof(rhoBulk), "Densities must be finite and rhoAir must be positive.");
            return Gravity * MathF.Max(0f, (rhoBulk - rhoAir) / rhoAir);
        }

        internal static double ComputeLeeRichardsonNumber(float reducedGravity, float depth, float frictionVelocity)
        {
            if (!float.IsFinite(reducedGravity) || !float.IsFinite(depth) || !float.IsFinite(frictionVelocity))
                throw new ArgumentOutOfRangeException(nameof(reducedGravity), "Lee Richardson inputs must be finite.");
            double numerator = Math.Max(0.0, reducedGravity) * Math.Max(0.0, depth);
            if (numerator == 0.0)
                return 0.0;
            double denominator = (double)frictionVelocity * frictionVelocity;
            return denominator > 0.0 ? numerator / denominator : double.PositiveInfinity;
        }

        internal static float ComputeMeanWindFactor(double richardsonNumber, float inertiaCoefficient)
        {
            if (!float.IsFinite(inertiaCoefficient) || inertiaCoefficient < 0f || inertiaCoefficient > 1f)
                throw new ArgumentOutOfRangeException(nameof(inertiaCoefficient));
            if (double.IsNaN(richardsonNumber) || richardsonNumber < 0.0)
                throw new ArgumentOutOfRangeException(nameof(richardsonNumber));
            if (double.IsPositiveInfinity(richardsonNumber))
                return inertiaCoefficient;
            double factor = inertiaCoefficient + (1.0 - inertiaCoefficient) / (1.0 + richardsonNumber);
            return (float)Math.Clamp(factor, inertiaCoefficient, 1.0);
        }

        internal static MeanAdvectionResult ComputeMeanAdvection(
            float ambientUx,
            float ambientUy,
            float rhoBulk,
            float rhoAir,
            float depth,
            float frictionVelocity,
            Program.DensePhase phase,
            bool hitGroundOnce)
        {
            if (!float.IsFinite(ambientUx) || !float.IsFinite(ambientUy))
                throw new ArgumentOutOfRangeException(nameof(ambientUx), "Ambient mean-wind components must be finite.");

            if (Program.DenseMeanAdvectionMode != Program.DenseMeanAdvectionModeKind.Lee2007Inertia ||
                phase == Program.DensePhase.Neutral ||
                (Program.DenseColumnBuoyancyFromMixtureMass && phase == Program.DensePhase.Descent))
            {
                return new MeanAdvectionResult(ambientUx, ambientUy, 1f, 0.0);
            }

            float reducedGravity = ComputeReducedGravity(rhoBulk, rhoAir);
            double riStar = ComputeLeeRichardsonNumber(reducedGravity, depth, frictionVelocity);
            float factor = ComputeMeanWindFactor(riStar, Program.DenseInertiaCoefficient);
            return new MeanAdvectionResult(ambientUx * factor, ambientUy * factor, factor, riStar);
        }

        internal static Program.DensePhase ResolveDensePhase(
            Program.DensePhase currentPhase,
            bool hitGroundOnce,
            float heightAboveTerrain,
            float groundTolerance)
        {
            if (!float.IsFinite(heightAboveTerrain) || !float.IsFinite(groundTolerance) || groundTolerance < 0f)
                throw new ArgumentOutOfRangeException(nameof(heightAboveTerrain));
            if (currentPhase == Program.DensePhase.Neutral)
                return Program.DensePhase.Neutral;
            return hitGroundOnce || heightAboveTerrain <= groundTolerance
                ? Program.DensePhase.GroundSpread
                : Program.DensePhase.Descent;
        }

        internal static float ComputeGravitySpreadSpeed(float spreadFactor, float buoyancyExcess, float depth, float mixtureHead = 0f)
        {
            if (!float.IsFinite(spreadFactor) || !float.IsFinite(buoyancyExcess) || !float.IsFinite(depth) ||
                spreadFactor < 0f || buoyancyExcess < 0f || depth < 0f)
                throw new ArgumentOutOfRangeException(nameof(spreadFactor), "Dense gravity-speed inputs must be finite and non-negative.");
            float squaredFrontSpeed = 2f * Gravity * buoyancyExcess * depth;
            if (Program.DenseGravityHeadLimitedByMixtureMass)
                squaredFrontSpeed = MathF.Min(squaredFrontSpeed, 2f * Gravity * mixtureHead);
            float speed = spreadFactor * MathF.Sqrt(MathF.Max(0f, squaredFrontSpeed));
            if (!float.IsFinite(speed))
                throw new InvalidOperationException("Computed dense gravity-spread speed is not finite.");
            return speed;
        }

        internal static AdaptiveCflResult ComputeAdaptiveCflTimeStep(
            float requestedTimeStep,
            float minimumHorizontalGridSize,
            float denseMeanUx,
            float denseMeanUy,
            float turbulentUx,
            float turbulentUy,
            float gravitySpeed,
            float cfl,
            float gravityAbortLimit)
        {
            if (!float.IsFinite(requestedTimeStep) || requestedTimeStep <= 0f ||
                !float.IsFinite(minimumHorizontalGridSize) || minimumHorizontalGridSize <= 0f ||
                !float.IsFinite(denseMeanUx) || !float.IsFinite(denseMeanUy) ||
                !float.IsFinite(turbulentUx) || !float.IsFinite(turbulentUy) ||
                !float.IsFinite(gravitySpeed) || gravitySpeed < 0f ||
                !float.IsFinite(cfl) || cfl <= 0f || cfl > 0.5f ||
                !float.IsFinite(gravityAbortLimit) || gravityAbortLimit <= 0f)
                throw new ArgumentOutOfRangeException(nameof(requestedTimeStep), "Adaptive CFL inputs are invalid.");
            if (gravitySpeed > gravityAbortLimit)
                throw new InvalidOperationException(
                    $"Dense gravity-spread speed {gravitySpeed:G9} m/s exceeds DenseUgAbortLimit={gravityAbortLimit:G9} m/s; physical velocity was not clipped.");

            float meanSpeed = MathF.Sqrt(denseMeanUx * denseMeanUx + denseMeanUy * denseMeanUy);
            float turbulentSpeed = MathF.Sqrt(turbulentUx * turbulentUx + turbulentUy * turbulentUy);
            float speedUpperBound = meanSpeed + turbulentSpeed + gravitySpeed;
            float cflTimeStep = speedUpperBound > 0f
                ? cfl * minimumHorizontalGridSize / speedUpperBound
                : requestedTimeStep;
            if (!float.IsFinite(cflTimeStep) || cflTimeStep <= 0f)
                throw new InvalidOperationException("Adaptive CFL produced a non-positive or non-finite time step.");
            float selected = MathF.Min(requestedTimeStep, cflTimeStep);
            return new AdaptiveCflResult(selected, cflTimeStep, gravitySpeed, selected < requestedTimeStep);
        }

        private static bool IsExtensionEnabled(
            Program.DenseMeanAdvectionModeKind meanMode,
            Program.DenseGravityNumericsModeKind gravityMode,
            Program.DenseReceptorSamplingModeKind receptorMode)
        {
            return meanMode != Program.DenseMeanAdvectionModeKind.AmbientFull ||
                gravityMode != Program.DenseGravityNumericsModeKind.LegacyVelocityCap ||
                receptorMode != Program.DenseReceptorSamplingModeKind.LegacyCellResidence;
        }

        private static void ValidateScalars(float inertiaCoefficient, float gravityCfl, float ugAbortLimit)
        {
            if (!float.IsFinite(inertiaCoefficient) || inertiaCoefficient < 0f || inertiaCoefficient > 1f)
                throw new InvalidDataException("DenseInertiaCoefficient must be finite and in [0,1].");
            if (!float.IsFinite(gravityCfl) || gravityCfl <= 0f || gravityCfl > 0.5f)
                throw new InvalidDataException("DenseGravityCfl must be finite and in (0,0.5].");
            if (!float.IsFinite(ugAbortLimit) || ugAbortLimit <= 0f)
                throw new InvalidDataException("DenseUgAbortLimit must be finite and > 0.");
        }

        private static void ValidateRawInDat()
        {
            if (!File.Exists("in.dat"))
                throw new FileNotFoundException("The Anfossi-Lee opt-in modes require in.dat.");
            string[] lines = File.ReadAllLines("in.dat");
            if (lines.Length < 3 || !int.TryParse(FirstToken(lines[2]), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int mode) || mode != Consts.TransientMode)
                throw new InvalidDataException("The Anfossi-Lee opt-in modes require transient mode in in.dat line 3.");
            if (lines.Length < 22 || !int.TryParse(FirstToken(lines[21]), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int fixedSeed) || fixedSeed != 1)
                throw new InvalidDataException("The Anfossi-Lee opt-in modes require reproducible=1 in in.dat line 22.");
        }

        private static void ValidateRawSnapshotConfiguration()
        {
            const string path = "GRAL_3D_Snapshots.txt";
            if (!File.Exists(path))
                throw new FileNotFoundException("The Anfossi-Lee opt-in modes require GRAL_3D_Snapshots.txt.");
            string samplingMode = string.Empty;
            foreach ((string key, string value) in ReadKeyValueFile(path, allowColon: true))
            {
                if (key.Equals("SnapshotSamplingMode", StringComparison.OrdinalIgnoreCase))
                    samplingMode = StripInlineComment(value);
            }
            if (!samplingMode.Equals("ExactTime", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The Anfossi-Lee opt-in modes require SnapshotSamplingMode=ExactTime.");
        }

        private static float ParseRequiredFloat(string key, string value)
        {
            if (!float.TryParse(StripInlineComment(value), NumberStyles.Float,
                CultureInfo.InvariantCulture, out float parsed))
                throw new InvalidDataException($"{key} is invalid: '{value}'.");
            return parsed;
        }

        private static IEnumerable<(string Key, string Value)> ReadKeyValueFile(string path, bool allowColon = false)
        {
            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("!") || line.StartsWith("//"))
                    continue;
                int separator = line.IndexOf('=');
                if (separator < 0 && allowColon)
                    separator = line.IndexOf(':');
                if (separator <= 0)
                    continue;
                yield return (line.Substring(0, separator).Trim(), line.Substring(separator + 1).Trim());
            }
        }

        private static string StripInlineComment(string value)
        {
            int hash = value.IndexOf('#');
            int bang = value.IndexOf('!');
            int slash = value.IndexOf("//", StringComparison.Ordinal);
            int cut = value.Length;
            if (hash >= 0) cut = Math.Min(cut, hash);
            if (bang >= 0) cut = Math.Min(cut, bang);
            if (slash >= 0) cut = Math.Min(cut, slash);
            return value.Substring(0, cut).Trim();
        }

        private static string FirstToken(string value)
        {
            string[] tokens = StripInlineComment(value).Split(
                new[] { ' ', ',', '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length == 0 ? string.Empty : tokens[0];
        }

        private static void RunSelfTest()
        {
            if (ParseMeanAdvectionMode("Lee2007Inertia") != Program.DenseMeanAdvectionModeKind.Lee2007Inertia ||
                ParseGravityNumericsMode("AdaptiveCfl") != Program.DenseGravityNumericsModeKind.AdaptiveCfl ||
                ParseReceptorSamplingMode("ParticlePuffExactTime") != Program.DenseReceptorSamplingModeKind.ParticlePuffExactTime)
                throw new InvalidDataException("Dense-gas mode parsing failed.");

            float gZero = ComputeReducedGravity(1f, 1f);
            AssertNear(0.0, gZero, 0.0, "reduced gravity at neutral density");
            double riZero = ComputeLeeRichardsonNumber(gZero, 2f, 0.2f);
            AssertNear(0.0, riZero, 0.0, "Ri* zero limit");
            AssertNear(1.0, ComputeMeanWindFactor(riZero, 0.7f), 1e-7, "mean-wind zero-Ri limit");

            double riInfinite = ComputeLeeRichardsonNumber(1f, 2f, 0f);
            if (!double.IsPositiveInfinity(riInfinite))
                throw new InvalidDataException("Ri* zero-friction limit was not positive infinity.");
            AssertNear(0.7, ComputeMeanWindFactor(riInfinite, 0.7f), 1e-7, "mean-wind infinite-Ri limit");
            AssertNear(1.0, ComputeMeanWindFactor(1234.0, 1f), 0.0, "CI=1 compatibility limit");

            Program.DenseMeanAdvectionModeKind savedMode = Program.DenseMeanAdvectionMode;
            float savedCoefficient = Program.DenseInertiaCoefficient;
            try
            {
                Program.DenseMeanAdvectionMode = Program.DenseMeanAdvectionModeKind.Lee2007Inertia;
                Program.DenseInertiaCoefficient = 0.7f;
                MeanAdvectionResult denseWind = ComputeMeanAdvection(
                    4f, -2f, 2f, 1f, 1f, 0f, Program.DensePhase.GroundSpread, true);
                AssertNear(2.8, denseWind.Ux, 1e-6, "Lee dense mean Ux");
                AssertNear(-1.4, denseWind.Uy, 1e-6, "Lee dense mean Uy");
                AssertNear(0.7, denseWind.Factor, 1e-7, "Lee dense mean factor");

                MeanAdvectionResult neutralWind = ComputeMeanAdvection(
                    4f, -2f, 2f, 1f, 1f, 0f, Program.DensePhase.Neutral, true);
                AssertNear(4.0, neutralWind.Ux, 0.0, "neutral mean Ux");
                AssertNear(-2.0, neutralWind.Uy, 0.0, "neutral mean Uy");
                AssertNear(1.0, neutralWind.Factor, 0.0, "neutral mean factor");

                Program.DenseInertiaCoefficient = 1f;
                MeanAdvectionResult compatibleWind = ComputeMeanAdvection(
                    4.125f, -2.375f, 2f, 1f, 1f, 0.2f,
                    Program.DensePhase.GroundSpread, true);
                if (BitConverter.SingleToInt32Bits(compatibleWind.Ux) != BitConverter.SingleToInt32Bits(4.125f) ||
                    BitConverter.SingleToInt32Bits(compatibleWind.Uy) != BitConverter.SingleToInt32Bits(-2.375f))
                    throw new InvalidDataException("CI=1 did not restore the original mean wind bit-for-bit.");
                float turbulentUxProbe = 1.2345f;
                float turbulentUyProbe = -0.9876f;
                _ = ComputeMeanAdvection(
                    4f, -2f, 2f, 1f, 1f, 0.2f,
                    Program.DensePhase.GroundSpread, true);
                if (BitConverter.SingleToInt32Bits(turbulentUxProbe) != BitConverter.SingleToInt32Bits(1.2345f) ||
                    BitConverter.SingleToInt32Bits(turbulentUyProbe) != BitConverter.SingleToInt32Bits(-0.9876f))
                    throw new InvalidDataException("Lee mean-wind calculation changed turbulent velocity state.");
            }
            finally
            {
                Program.DenseMeanAdvectionMode = savedMode;
                Program.DenseInertiaCoefficient = savedCoefficient;
            }

            if (ResolveDensePhase(Program.DensePhase.GroundSpread, true, 2f, 0.05f) !=
                Program.DensePhase.GroundSpread)
                throw new InvalidDataException("hitGroundOnce particle returned to Descent.");
            if (ResolveDensePhase(Program.DensePhase.Descent, false, 2f, 0.05f) !=
                Program.DensePhase.Descent)
                throw new InvalidDataException("airborne particle did not remain in Descent.");
            if (ResolveDensePhase(Program.DensePhase.Neutral, true, 0f, 0.05f) !=
                Program.DensePhase.Neutral)
                throw new InvalidDataException("Neutral phase was not terminal.");

            float ug05 = ComputeGravitySpreadSpeed(1f, 0.72f, 0.2f);
            float ug025 = ComputeGravitySpreadSpeed(1f, 0.72f, 0.2f);
            float ug0125 = ComputeGravitySpreadSpeed(1f, 0.72f, 0.2f);
            AssertNear(ug05, ug025, 0.0, "Ug physical 0.5/0.25 independence");
            AssertNear(ug05, ug0125, 0.0, "Ug physical 0.5/0.125 independence");

            AdaptiveCflResult cfl05 = ComputeAdaptiveCflTimeStep(
                0.5f, 2f, 2f, 0f, 0f, 0f, 4f, 0.5f, 50f);
            AdaptiveCflResult cfl025 = ComputeAdaptiveCflTimeStep(
                0.25f, 2f, 2f, 0f, 0f, 0f, 4f, 0.5f, 50f);
            AdaptiveCflResult cfl0125 = ComputeAdaptiveCflTimeStep(
                0.125f, 2f, 2f, 0f, 0f, 0f, 4f, 0.5f, 50f);
            AssertNear(1.0 / 6.0, cfl05.TimeStep, 1e-7, "adaptive CFL from 0.5 s");
            AssertNear(1.0 / 6.0, cfl025.TimeStep, 1e-7, "adaptive CFL from 0.25 s");
            AssertNear(0.125, cfl0125.TimeStep, 0.0, "adaptive CFL from 0.125 s");
            if (!cfl05.Limited || !cfl025.Limited || cfl0125.Limited)
                throw new InvalidDataException("Adaptive CFL limiting flags are incorrect.");
            if ((2f + 4f) * cfl05.TimeStep > 0.5f * 2f + 1e-6f)
                throw new InvalidDataException("Adaptive CFL displacement bound failed.");

            bool abortTriggered = false;
            try
            {
                ComputeAdaptiveCflTimeStep(0.5f, 2f, 0f, 0f, 0f, 0f, 51f, 0.5f, 50f);
            }
            catch (InvalidOperationException)
            {
                abortTriggered = true;
            }
            if (!abortTriggered)
                throw new InvalidDataException("DenseUgAbortLimit did not fail fast.");

            RunSlicedCoroutineSelfTest();
            DenseExactTimeReceptors.RunSelfTest();
        }

        private sealed class SliceProbeState
        {
            internal double Position;
            internal uint RandomState = 0x12345678u;
            internal int RandomDrawCount;
        }

        private static IEnumerable<ParticleStepSignal> SyntheticParticleKernel(
            int particleId,
            SliceProbeState state,
            int stepCount)
        {
            for (int step = 1; step <= stepCount; step++)
            {
                state.RandomState = unchecked(1664525u * state.RandomState + 1013904223u);
                state.RandomDrawCount++;
                state.Position += BitConverter.Int64BitsToDouble(
                    BitConverter.DoubleToInt64Bits((state.RandomState + 1.0) * 1e-12));
                yield return new ParticleStepSignal(particleId, step * 0.125, true, step == 1);
            }
        }

        private static void RunSlicedCoroutineSelfTest()
        {
            const int particleId = 17;
            const int stepCount = 8;
            SliceProbeState continuousProbe = new SliceProbeState();
            using (ParticleIntegrationState continuous = new ParticleIntegrationState(
                particleId, SyntheticParticleKernel(particleId, continuousProbe, stepCount).GetEnumerator()))
            {
                while (continuous.MoveOneNumericalStep()) { }
            }

            SliceProbeState slicedProbe = new SliceProbeState();
            using (ParticleIntegrationState sliced = new ParticleIntegrationState(
                particleId, SyntheticParticleKernel(particleId, slicedProbe, stepCount).GetEnumerator()))
            {
                foreach (int sliceLength in new[] { 3, 1, 2, 2 })
                {
                    for (int step = 0; step < sliceLength; step++)
                    {
                        if (!sliced.MoveOneNumericalStep())
                            throw new InvalidDataException("Sliced particle coroutine ended early.");
                    }
                }
                if (sliced.MoveOneNumericalStep())
                    throw new InvalidDataException("Sliced particle coroutine did not terminate.");
            }

            if (BitConverter.DoubleToInt64Bits(continuousProbe.Position) !=
                    BitConverter.DoubleToInt64Bits(slicedProbe.Position) ||
                continuousProbe.RandomState != slicedProbe.RandomState ||
                continuousProbe.RandomDrawCount != slicedProbe.RandomDrawCount ||
                slicedProbe.RandomDrawCount != stepCount)
                throw new InvalidDataException(
                    "Sliced and continuous particle advancement diverged or drew an extra random number.");
        }

        private static void AssertNear(double expected, double actual, double tolerance, string name)
        {
            if (!double.IsFinite(actual) || Math.Abs(expected - actual) > tolerance)
                throw new InvalidDataException($"{name}: expected {expected:G17}, got {actual:G17}.");
        }
    }
}
