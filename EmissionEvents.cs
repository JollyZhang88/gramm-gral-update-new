#region Copyright
///<remarks>
/// <Graz Lagrangian Particle Dispersion Model>
/// Copyright (C) [2019]  [Dietmar Oettl, Markus Kuntner]
/// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License.
///</remarks>
#endregion

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace GRAL_2001
{
    /// <summary>
    /// Parses explicit physical emission events and maps their numerical particles onto
    /// the source-ordered particle range used by StartCoordinates.
    /// </summary>
    internal static class EmissionEventScheduler
    {
        private enum EventMode : byte
        {
            InstantMass,
            ConstantRate
        }

        private sealed class EmissionEvent
        {
            internal string Id = string.Empty;
            internal int SourceType;
            internal int SourceId;
            internal EventMode Mode;
            internal double StartSeconds;
            internal double EndSeconds;
            internal double TotalMassKg;
            internal int ParticleCount;
            internal int InputOrder;
        }

        private readonly struct ParticleAssignment
        {
            internal readonly int SourceType;
            internal readonly int SourceId;
            internal readonly double ReleaseSeconds;
            internal readonly double PhysicalMassKg;

            internal ParticleAssignment(int sourceType, int sourceId, double releaseSeconds, double physicalMassKg)
            {
                SourceType = sourceType;
                SourceId = sourceId;
                ReleaseSeconds = releaseSeconds;
                PhysicalMassKg = physicalMassKg;
            }
        }

        private static readonly List<EmissionEvent> Events = new List<EmissionEvent>();
        private static ParticleAssignment[] Assignments = Array.Empty<ParticleAssignment>();
        private static string LoadedPath = string.Empty;
        private static double TotalPhysicalMassKg;

        internal static int EventCount => Events.Count;
        internal static double LoadedTotalPhysicalMassKg => TotalPhysicalMassKg;

        internal static void RejectLegacyEmissionTimeseriesFile()
        {
            string legacyPath = Path.GetFullPath("emissions_timeseries.txt");
            if (File.Exists(legacyPath))
            {
                throw new InvalidDataException(
                    "SnapshotSamplingMode=ExactTime uses GRAL_Emission_Events.csv as the only release schedule; " +
                    $"remove the conflicting legacy file before starting: {legacyPath}");
            }
        }

        internal static void Clear()
        {
            Events.Clear();
            Assignments = Array.Empty<ParticleAssignment>();
            LoadedPath = string.Empty;
            TotalPhysicalMassKg = 0.0;
        }

        internal static void LoadAndValidate(string fileName)
        {
            Clear();
            if (string.IsNullOrWhiteSpace(fileName))
                throw new InvalidDataException("EmissionEventsFile is empty.");

            string fullPath = Path.GetFullPath(fileName);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("ExactTime emission-event file was not found.", fullPath);

            string[] lines = File.ReadAllLines(fullPath);
            int headerLine = -1;
            List<string> header = null;
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#") || trimmed.StartsWith("!") || trimmed.StartsWith("//"))
                    continue;
                headerLine = i;
                header = ParseCsvLine(lines[i]);
                break;
            }

            if (headerLine < 0 || header == null)
                throw new InvalidDataException("Emission event file has no CSV header.");

            Dictionary<string, int> columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < header.Count; i++)
            {
                string name = header[i].Trim();
                if (name.Length > 0 && !columns.TryAdd(name, i))
                    throw new InvalidDataException($"Duplicate emission-event column '{name}'.");
            }

            string[] required = { "event_id", "source_type", "source_id", "mode", "start_s", "end_s", "total_mass_kg", "rate_kg_s", "particle_count" };
            foreach (string name in required)
            {
                if (!columns.ContainsKey(name))
                    throw new InvalidDataException($"Emission event file is missing required column '{name}'.");
            }

            HashSet<string> eventIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int inputOrder = 0;
            for (int lineIndex = headerLine + 1; lineIndex < lines.Length; lineIndex++)
            {
                string trimmed = lines[lineIndex].Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#") || trimmed.StartsWith("!") || trimmed.StartsWith("//"))
                    continue;

                List<string> values = ParseCsvLine(lines[lineIndex]);
                string Get(string name)
                {
                    int column = columns[name];
                    return column < values.Count ? values[column].Trim() : string.Empty;
                }

                int displayLine = lineIndex + 1;
                string id = Get("event_id");
                if (id.Length == 0)
                    throw new InvalidDataException($"Emission event line {displayLine}: event_id is empty.");
                if (!eventIds.Add(id))
                    throw new InvalidDataException($"Emission event line {displayLine}: duplicate event_id '{id}'.");

                int sourceType = ParseSourceType(Get("source_type"), displayLine);
                int sourceId = ParseRequiredInt(Get("source_id"), "source_id", displayLine);
                int sourceCount = GetSourceCount(sourceType);
                if (sourceId < 1 || sourceId > sourceCount)
                    throw new InvalidDataException($"Emission event line {displayLine}: {SourceTypeName(sourceType)} source_id={sourceId} is outside 1..{sourceCount}.");

                double start = ParseRequiredDouble(Get("start_s"), "start_s", displayLine);
                if (!double.IsFinite(start) || start < 0.0)
                    throw new InvalidDataException($"Emission event line {displayLine}: start_s must be finite and >= 0.");

                int particleCount = ParseRequiredInt(Get("particle_count"), "particle_count", displayLine);
                if (particleCount <= 0)
                    throw new InvalidDataException($"Emission event line {displayLine}: particle_count must be > 0.");

                string modeText = Get("mode").ToLowerInvariant();
                EventMode mode;
                double end;
                double totalMass;
                if (modeText == "instant_mass")
                {
                    mode = EventMode.InstantMass;
                    end = start;
                    totalMass = ParseRequiredDouble(Get("total_mass_kg"), "total_mass_kg", displayLine);
                    if (!double.IsFinite(totalMass) || totalMass <= 0.0)
                        throw new InvalidDataException($"Emission event line {displayLine}: total_mass_kg must be finite and > 0 for instant_mass.");
                }
                else if (modeText == "constant_rate")
                {
                    mode = EventMode.ConstantRate;
                    end = ParseRequiredDouble(Get("end_s"), "end_s", displayLine);
                    double rate = ParseRequiredDouble(Get("rate_kg_s"), "rate_kg_s", displayLine);
                    if (!double.IsFinite(end) || end <= start)
                        throw new InvalidDataException($"Emission event line {displayLine}: end_s must be finite and > start_s for constant_rate.");
                    if (!double.IsFinite(rate) || rate <= 0.0)
                        throw new InvalidDataException($"Emission event line {displayLine}: rate_kg_s must be finite and > 0 for constant_rate.");
                    totalMass = rate * (end - start);
                    if (!double.IsFinite(totalMass) || totalMass <= 0.0)
                        throw new InvalidDataException($"Emission event line {displayLine}: integrated constant-rate mass is invalid.");
                }
                else
                {
                    throw new InvalidDataException($"Emission event line {displayLine}: mode must be instant_mass or constant_rate.");
                }

                Events.Add(new EmissionEvent
                {
                    Id = id,
                    SourceType = sourceType,
                    SourceId = sourceId,
                    Mode = mode,
                    StartSeconds = start,
                    EndSeconds = end,
                    TotalMassKg = totalMass,
                    ParticleCount = particleCount,
                    InputOrder = inputOrder++
                });
            }

            if (Events.Count == 0)
                throw new InvalidDataException("Emission event file contains no events.");

            double simulationEnd = Program.TAUS * Math.Max(1, Program.MeteoTimeSer.Count);
            foreach (EmissionEvent emissionEvent in Events)
            {
                double lastEventTime = emissionEvent.Mode == EventMode.InstantMass ? emissionEvent.StartSeconds : emissionEvent.EndSeconds;
                if (lastEventTime > simulationEnd + 1e-9)
                    throw new InvalidDataException($"Emission event '{emissionEvent.Id}' ends at {lastEventTime.ToString("0.###", CultureInfo.InvariantCulture)} s, beyond the available meteorological duration {simulationEnd.ToString("0.###", CultureInfo.InvariantCulture)} s.");
            }

            LoadedPath = fullPath;
            TotalPhysicalMassKg = Events.Sum(item => item.TotalMassKg);
            string info = $"ExactTime emission events loaded: file={LoadedPath}, events={Events.Count}, total_mass={TotalPhysicalMassKg.ToString("G17", CultureInfo.InvariantCulture)} kg";
            Console.WriteLine(info);
            ProgramWriters.LogfileGralCoreWrite(info);
        }

        internal static int ConfigureParticleCounts(out double normalizedMeanParticleMass)
        {
            if (Events.Count == 0)
                throw new InvalidOperationException("Emission events must be loaded before particle allocation.");

            Program.PS_PartNumb.Initialize(); Program.PS_PartSum = 0;
            Program.TS_PartNumb.Initialize(); Program.TS_PartSum = 0;
            Program.LS_PartNumb.Initialize(); Program.LS_PartSum = 0;
            Program.AS_PartNumb.Initialize(); Program.AS_PartSum = 0;
            Program.VS_PartNumb.Initialize(); Program.VS_PartSum = 0;

            long totalParticlesLong = 0;
            foreach (EmissionEvent emissionEvent in Events)
            {
                totalParticlesLong += emissionEvent.ParticleCount;
                if (totalParticlesLong > int.MaxValue - 2)
                    throw new InvalidDataException("Emission event particle_count sum exceeds the supported Int32 capacity.");
                AddSourceParticleCount(emissionEvent.SourceType, emissionEvent.SourceId, emissionEvent.ParticleCount);
            }

            int totalParticles = checked((int)totalParticlesLong);
            Assignments = new ParticleAssignment[totalParticles + 1];
            int particleIndex = 1;
            int[] sourceOrder = { Consts.SourceTypePoint, Consts.SourceTypePortal, Consts.SourceTypeLine, Consts.SourceTypeArea, Consts.SourceTypeVolume };
            foreach (int sourceType in sourceOrder)
            {
                int sourceCount = GetSourceCount(sourceType);
                for (int sourceId = 1; sourceId <= sourceCount; sourceId++)
                {
                    IEnumerable<EmissionEvent> sourceEvents = Events
                        .Where(item => item.SourceType == sourceType && item.SourceId == sourceId)
                        .OrderBy(item => item.StartSeconds)
                        .ThenBy(item => item.InputOrder);

                    foreach (EmissionEvent emissionEvent in sourceEvents)
                    {
                        double particleMassKg = emissionEvent.TotalMassKg / emissionEvent.ParticleCount;
                        for (int q = 0; q < emissionEvent.ParticleCount; q++)
                        {
                            double release = emissionEvent.Mode == EventMode.InstantMass
                                ? emissionEvent.StartSeconds
                                : emissionEvent.StartSeconds + (q + 0.5) * (emissionEvent.EndSeconds - emissionEvent.StartSeconds) / emissionEvent.ParticleCount;
                            Assignments[particleIndex++] = new ParticleAssignment(sourceType, sourceId, release, particleMassKg);
                        }
                    }
                }
            }

            if (particleIndex != totalParticles + 1)
                throw new InvalidOperationException("Internal emission-event particle mapping is incomplete.");

            Program.ParticlesPerReleaseStep = totalParticles;
            Program.TotalParticleCapacity = totalParticles;
            Program.ActiveParticleMax = 0;
            Program.TransientReleaseEnabled = false;

            double normalizedTotalMass = TotalPhysicalMassKg * 1e9 / (Program.GridVolume * Program.TAUS);
            normalizedMeanParticleMass = normalizedTotalMass / totalParticles;

            string info = $"ExactTime event particles: count={totalParticles}, physical_mass={TotalPhysicalMassKg.ToString("G17", CultureInfo.InvariantCulture)} kg";
            Console.WriteLine(info);
            ProgramWriters.LogfileGralCoreWrite(info);
            return totalParticles;
        }

        internal static void ApplyParticleMetadata()
        {
            if (Assignments.Length != Program.NTEILMAX + 1)
                throw new InvalidOperationException("Emission-event assignments do not match the allocated particle range.");

            double normalizedMassSum = 0.0;
            int validParticles = 0;
            for (int particle = 1; particle <= Program.NTEILMAX; particle++)
            {
                ParticleAssignment assignment = Assignments[particle];
                Program.ParticleReleaseTimeSeconds[particle] = assignment.ReleaseSeconds;
                Program.ParticleClockSeconds[particle] = assignment.ReleaseSeconds;
                Program.ParticleNextSampleTimeSeconds[particle] = ComputeFirstSampleAtOrAfter(assignment.ReleaseSeconds);

                if (Program.ParticleSource[particle] == 0)
                {
                    Program.ParticleMass[particle] = 0.0;
                    continue;
                }

                if (Program.SourceType[particle] != assignment.SourceType || Program.ParticleSource[particle] != assignment.SourceId)
                    throw new InvalidOperationException($"Particle {particle} source mapping mismatch: initialized type/id={Program.SourceType[particle]}/{Program.ParticleSource[particle]}, event type/id={assignment.SourceType}/{assignment.SourceId}.");

                double normalizedMass = assignment.PhysicalMassKg * 1e9 / (Program.GridVolume * Program.TAUS);
                Program.ParticleMass[particle] = normalizedMass;
                normalizedMassSum += normalizedMass;
                validParticles++;

                if (Program.ParticleMode[particle] < Consts.DepoOnly && Program.EmissionPerSG != null)
                {
                    int sourceGroupIndex = Program.SourceGroups.IndexOf(Program.ParticleSG[particle]);
                    if (sourceGroupIndex >= 0 && sourceGroupIndex < Program.EmissionPerSG.Length)
                        Program.EmissionPerSG[sourceGroupIndex] += normalizedMass;
                }
            }

            Program.ActiveParticleMax = Program.NTEILMAX;
            string info = $"ExactTime particle metadata applied: valid={validParticles}/{Program.NTEILMAX}, normalized_mass_sum={normalizedMassSum.ToString("G17", CultureInfo.InvariantCulture)}";
            Console.WriteLine(info);
            ProgramWriters.LogfileGralCoreWrite(info);
        }

        internal static double ComputeFirstSampleAtOrAfter(double timeSeconds)
        {
            const double epsilon = 1e-10;
            double first = Program.SnapshotStartSeconds;
            double end = Program.SnapshotEndSeconds;
            double interval = Program.SnapshotIntervalSeconds;
            if (timeSeconds > end + epsilon)
                return double.PositiveInfinity;

            double sample;
            if (timeSeconds <= first + epsilon)
            {
                sample = first;
            }
            else
            {
                double steps = Math.Ceiling((timeSeconds - first - epsilon) / interval);
                sample = first + Math.Max(0.0, steps) * interval;
            }

            return sample <= end + epsilon ? sample : double.PositiveInfinity;
        }

        internal static double AdvanceSampleTime(double currentSample)
        {
            if (!double.IsFinite(currentSample))
                return double.PositiveInfinity;
            double next = currentSample + Program.SnapshotIntervalSeconds;
            return next <= Program.SnapshotEndSeconds + 1e-10 ? next : double.PositiveInfinity;
        }

        private static void AddSourceParticleCount(int sourceType, int sourceId, int count)
        {
            switch (sourceType)
            {
                case Consts.SourceTypePoint:
                    Program.PS_PartNumb[sourceId] = checked(Program.PS_PartNumb[sourceId] + count);
                    Program.PS_PartSum = checked(Program.PS_PartSum + count);
                    break;
                case Consts.SourceTypePortal:
                    Program.TS_PartNumb[sourceId] = checked(Program.TS_PartNumb[sourceId] + count);
                    Program.TS_PartSum = checked(Program.TS_PartSum + count);
                    break;
                case Consts.SourceTypeLine:
                    Program.LS_PartNumb[sourceId] = checked(Program.LS_PartNumb[sourceId] + count);
                    Program.LS_PartSum = checked(Program.LS_PartSum + count);
                    break;
                case Consts.SourceTypeArea:
                    Program.AS_PartNumb[sourceId] = checked(Program.AS_PartNumb[sourceId] + count);
                    Program.AS_PartSum = checked(Program.AS_PartSum + count);
                    break;
                case Consts.SourceTypeVolume:
                    Program.VS_PartNumb[sourceId] = checked(Program.VS_PartNumb[sourceId] + count);
                    Program.VS_PartSum = checked(Program.VS_PartSum + count);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported source type {sourceType}.");
            }
        }

        private static int GetSourceCount(int sourceType)
        {
            return sourceType switch
            {
                Consts.SourceTypePoint => Program.PS_Count,
                Consts.SourceTypePortal => Program.TS_Count,
                Consts.SourceTypeLine => Program.LS_Count,
                Consts.SourceTypeArea => Program.AS_Count,
                Consts.SourceTypeVolume => Program.VS_Count,
                _ => 0
            };
        }

        private static int ParseSourceType(string text, int line)
        {
            return text.Trim().ToLowerInvariant() switch
            {
                "point" => Consts.SourceTypePoint,
                "portal" => Consts.SourceTypePortal,
                "line" => Consts.SourceTypeLine,
                "area" => Consts.SourceTypeArea,
                "volume" => Consts.SourceTypeVolume,
                _ => throw new InvalidDataException($"Emission event line {line}: unknown source_type '{text}'.")
            };
        }

        private static string SourceTypeName(int sourceType)
        {
            return sourceType switch
            {
                Consts.SourceTypePoint => "Point",
                Consts.SourceTypePortal => "Portal",
                Consts.SourceTypeLine => "Line",
                Consts.SourceTypeArea => "Area",
                Consts.SourceTypeVolume => "Volume",
                _ => "Unknown"
            };
        }

        private static int ParseRequiredInt(string value, string field, int line)
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                throw new InvalidDataException($"Emission event line {line}: {field} is not a valid integer.");
            return parsed;
        }

        private static double ParseRequiredDouble(string value, string field, int line)
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                throw new InvalidDataException($"Emission event line {line}: {field} is not a valid invariant-culture number.");
            return parsed;
        }

        private static List<string> ParseCsvLine(string line)
        {
            List<string> values = new List<string>();
            StringBuilder current = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (ch == '"')
                {
                    if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = !quoted;
                    }
                }
                else if (ch == ',' && !quoted)
                {
                    values.Add(current.ToString());
                    current.Clear();
                }
                else
                {
                    current.Append(ch);
                }
            }

            if (quoted)
                throw new InvalidDataException("Unterminated quote in emission-event CSV line.");
            values.Add(current.ToString());
            return values;
        }
    }
}
