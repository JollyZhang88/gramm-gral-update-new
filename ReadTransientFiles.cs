#region Copyright
///<remarks>
/// <Graz Lagrangian Particle Dispersion Model>
/// Copyright (C) [2019]  [Dietmar Oettl, Markus Kuntner]
/// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by
/// the Free Software Foundation version 3 of the License
/// This program is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of
/// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU General Public License for more details.
/// You should have received a copy of the GNU General Public License along with this program.  If not, see <https://www.gnu.org/licenses/>.
///</remarks>
#endregion

using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Globalization;//20260401add

namespace GRAL_2001
{
    public partial class ProgramReaders
    {
        /// <summary>
        /// Read the Transient Threshold value from file
        /// </summary>
        public float ReadTransientThreshold()
        {
            float trans_conc_threshold = 0;
            Program.TransConcThresholdEnabled = false; // 20260625 <=0 disables transient memory cutoff

            if (File.Exists("GRAL_Trans_Conc_Threshold.txt") == true)
            {
                try
                {
                    using (StreamReader sr = new StreamReader("GRAL_Trans_Conc_Threshold.txt"))
                    {
                            trans_conc_threshold = Convert.ToSingle(sr.ReadLine().Replace(".", Program.Decsep));
                            Program.TransConcThresholdEnabled = trans_conc_threshold > 0f; // 20260625 positive values enable cutoff
                        }
                    }
                    catch
                    { }
                }

            if (Program.TransConcThresholdEnabled)
            {
                trans_conc_threshold = Math.Max(trans_conc_threshold, float.Epsilon); // 20260625 positive threshold remains numerically safe
            }
            else
            {
                trans_conc_threshold = 0f; // 20260625 keep all positive transient memory cells
            }

            return trans_conc_threshold;
        }
        public void Read3DSnapshotSettings()//20260401add + 0402update
        {
            Program.Enable3DSnapshots = false;
            Program.SnapshotIntervalSeconds = 1.0;
            Program.SnapshotStartSeconds = 0.0;
            Program.SnapshotEndSeconds = double.MaxValue;
            Program.SnapshotIncludeInitialFrame = false;
            Program.SnapshotOutputDir = "3D_Snapshots";
            Program.SnapshotOutputFormat = "CompactSeries";
            Program.SnapshotWriterQueueCapacity = 2;
            Program.SnapshotAccumulatorMemoryMB = 1024;
            Program.EmissionEventsFile = "GRAL_Emission_Events.csv";
            Program.ExactTimeMaxIntegrationStepSeconds = 0.5;
            Program.SnapshotWriteFinalFrame = true;
            Program.SnapshotUseSourceGroupSum = true;
            Program.SnapshotSamplingMode = Program.SnapshotSamplingModeKind.StepEnd;
            Program.ExactTimeEventModeEnabled = false;
            Program.ExactTimeConfigurationError = string.Empty;
            Program.SnapshotNextTimeSeconds = Program.SnapshotStartSeconds;
            Program.SnapshotLastWrittenTimeSeconds = -1.0;
            Program.SnapshotFrameId = 0;
            Program.SnapshotNextBucketId = 0;
            Program.SnapshotIntraBuckets.Clear();

            const string cfg = "GRAL_3D_Snapshots.txt";
            if (!File.Exists(cfg)) return;

            try
            {
                bool firstTimeConfigured = false;
                foreach (string raw in File.ReadAllLines(cfg))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("!") || line.StartsWith("//")) continue;

                    int sep = line.IndexOf('=');
                    if (sep < 0) sep = line.IndexOf(':');
                    if (sep <= 0 || sep >= line.Length - 1) continue;

                    string key = line.Substring(0, sep).Trim().ToLowerInvariant();
                    string val = line.Substring(sep + 1).Trim();

                    switch (key)
                    {
                        case "enable3dsnapshots":
                            if (TryParseBoolValue(val, out bool b0)) Program.Enable3DSnapshots = b0;
                            break;
                        case "snapshotsamplingmode":
                            {
                                string mode = val.Trim().ToLowerInvariant();
                                if (mode == "stepend")
                                    Program.SnapshotSamplingMode = Program.SnapshotSamplingModeKind.StepEnd;
                                else if (mode == "intrastep")
                                    Program.SnapshotSamplingMode = Program.SnapshotSamplingModeKind.IntraStep;
                                else if (mode == "exacttime")
                                    Program.SnapshotSamplingMode = Program.SnapshotSamplingModeKind.ExactTime;
                                else
                                    ProgramWriters.LogfileProblemreportWrite("Invalid SnapshotSamplingMode. Fallback to StepEnd.");
                            }
                            break;
                        case "snapshotintervalseconds":
                            if (TryParseDoubleValue(val, out double d1)) Program.SnapshotIntervalSeconds = d1;
                            break;
                        case "snapshotstartseconds":
                            if (TryParseDoubleValue(val, out double d2))
                            {
                                Program.SnapshotStartSeconds = d2;
                                firstTimeConfigured = true;
                            }
                            break;
                        case "snapshotfirsttimeseconds":
                            if (TryParseDoubleValue(val, out double dFirst))
                            {
                                Program.SnapshotStartSeconds = dFirst;
                                firstTimeConfigured = true;
                            }
                            break;
                        case "snapshotendseconds":
                            if (TryParseDoubleValue(val, out double d3)) Program.SnapshotEndSeconds = d3;
                            break;
                        case "snapshotoutputdir":
                            Program.SnapshotOutputDir = val;
                            break;
                        case "snapshotoutputformat":
                            Program.SnapshotOutputFormat = val.Trim();
                            break;
                        case "snapshotwriterqueuecapacity":
                            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int queueCapacity))
                                Program.SnapshotWriterQueueCapacity = queueCapacity;
                            break;
                        case "snapshotaccumulatormemorymb":
                            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int memoryMb))
                                Program.SnapshotAccumulatorMemoryMB = memoryMb;
                            break;
                        case "snapshotincludeinitialframe":
                            if (TryParseBoolValue(val, out bool includeInitial)) Program.SnapshotIncludeInitialFrame = includeInitial;
                            break;
                        case "emissioneventsfile":
                            Program.EmissionEventsFile = val.Trim();
                            break;
                        case "exacttimemaxintegrationstepseconds":
                            if (TryParseDoubleValue(val, out double exactTimeMaxStep))
                                Program.ExactTimeMaxIntegrationStepSeconds = exactTimeMaxStep;
                            break;
                        case "snapshotwritefinalframe":
                            if (TryParseBoolValue(val, out bool b1)) Program.SnapshotWriteFinalFrame = b1;
                            break;
                        case "snapshotusesourcegroupsum":
                            if (TryParseBoolValue(val, out bool b2)) Program.SnapshotUseSourceGroupSum = b2;
                            break;
                    }
                }

                if (Program.SnapshotSamplingMode == Program.SnapshotSamplingModeKind.ExactTime)
                {
                    if (!firstTimeConfigured)
                        Program.SnapshotStartSeconds = Program.SnapshotIncludeInitialFrame ? 0.0 : 1.0;
                    if (double.IsPositiveInfinity(Program.SnapshotEndSeconds) || Program.SnapshotEndSeconds == double.MaxValue)
                        Program.SnapshotEndSeconds = Program.TAUS;
                }

                if (Program.SnapshotIntervalSeconds <= 0)
                {
                    Program.Enable3DSnapshots = false;
                    if (Program.SnapshotSamplingMode == Program.SnapshotSamplingModeKind.ExactTime)
                        Program.ExactTimeConfigurationError = "SnapshotIntervalSeconds must be > 0.";
                    ProgramWriters.LogfileProblemreportWrite("3D snapshot export disabled: SnapshotIntervalSeconds must be > 0.");
                    return;
                }

                Program.SnapshotStartSeconds = Math.Max(0, Program.SnapshotStartSeconds);

                if (Program.SnapshotEndSeconds < Program.SnapshotStartSeconds)
                {
                    Program.Enable3DSnapshots = false;
                    if (Program.SnapshotSamplingMode == Program.SnapshotSamplingModeKind.ExactTime)
                        Program.ExactTimeConfigurationError = "SnapshotEndSeconds < SnapshotFirstTimeSeconds.";
                    ProgramWriters.LogfileProblemreportWrite("3D snapshot export disabled: SnapshotEndSeconds < SnapshotStartSeconds.");
                    return;
                }

                if (string.IsNullOrWhiteSpace(Program.SnapshotOutputDir))
                    Program.SnapshotOutputDir = "3D_Snapshots";

                if (Program.SnapshotSamplingMode == Program.SnapshotSamplingModeKind.ExactTime)
                {
                    if (!string.Equals(Program.SnapshotOutputFormat, "CompactSeries", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("ExactTime supports SnapshotOutputFormat=CompactSeries only.");
                    if (Program.SnapshotWriterQueueCapacity < 1)
                        throw new InvalidDataException("SnapshotWriterQueueCapacity must be >= 1.");
                    if (Program.SnapshotAccumulatorMemoryMB < 16)
                        throw new InvalidDataException("SnapshotAccumulatorMemoryMB must be >= 16.");
                    if (!Program.SnapshotUseSourceGroupSum)
                        throw new InvalidDataException("The first ExactTime implementation requires SnapshotUseSourceGroupSum=true.");
                    if (string.IsNullOrWhiteSpace(Program.EmissionEventsFile))
                        throw new InvalidDataException("EmissionEventsFile must not be empty in ExactTime mode.");
                    if (!double.IsFinite(Program.ExactTimeMaxIntegrationStepSeconds) ||
                        Program.ExactTimeMaxIntegrationStepSeconds <= 0.0 ||
                        Program.ExactTimeMaxIntegrationStepSeconds > 0.5)
                    {
                        throw new InvalidDataException("ExactTimeMaxIntegrationStepSeconds must be finite and in (0, 0.5].");
                    }
                    if (Program.SnapshotStartSeconds == 0.0 && !Program.SnapshotIncludeInitialFrame)
                        throw new InvalidDataException("SnapshotFirstTimeSeconds=0 requires SnapshotIncludeInitialFrame=true.");
                }

                if (Program.Enable3DSnapshots)
                {
                    if (Program.SnapshotSamplingMode != Program.SnapshotSamplingModeKind.ExactTime)
                        Directory.CreateDirectory(Program.SnapshotOutputDir);
                    
                    Program.SnapshotLastWrittenTimeSeconds = -1.0;
                    Program.SnapshotFrameId = 0;
                    Program.SnapshotNextBucketId = 0;
                    Program.SnapshotIntraBuckets.Clear();
                    Program.SnapshotNextTimeSeconds =
                        (Program.SnapshotSamplingMode == Program.SnapshotSamplingModeKind.StepEnd)
                        ? Program.SnapshotStartSeconds
                        : Program.SnapshotStartSeconds + Program.SnapshotIntervalSeconds;

                    string exactTimeStepInfo =
                        Program.SnapshotSamplingMode == Program.SnapshotSamplingModeKind.ExactTime
                        ? $", max_integration_step={Program.ExactTimeMaxIntegrationStepSeconds:0.###}s"
                        : string.Empty;
                    string info =   $"3D snapshots enabled: mode={Program.SnapshotSamplingMode}, " +
                                    $"interval={Program.SnapshotIntervalSeconds:0.###}s, " +
                                    $"range=[{Program.SnapshotStartSeconds:0.###},{Program.SnapshotEndSeconds:0.###}]s" +
                                    exactTimeStepInfo + ", " +
                                    $"dir={Program.SnapshotOutputDir}";
                    Console.WriteLine(info);
                    ProgramWriters.LogfileGralCoreWrite(info);
                }
            }
            catch (Exception ex)
            {
                Program.Enable3DSnapshots = false;
                if (Program.SnapshotSamplingMode == Program.SnapshotSamplingModeKind.ExactTime)
                    Program.ExactTimeConfigurationError = ex.Message;
                string err = "Error reading GRAL_3D_Snapshots.txt. 3D snapshot export disabled: " + ex.Message;
                Console.WriteLine(err);
                ProgramWriters.LogfileProblemreportWrite(err);
            }
        }

        private static bool TryParseBoolValue(string value, out bool parsed)//20260401add
        {
            string v = value.Trim().ToLowerInvariant();
            if (bool.TryParse(v, out parsed)) return true;
            if (v == "1" || v == "y" || v == "yes" || v == "j" || v == "on") { parsed = true; return true; }
            if (v == "0" || v == "n" || v == "no" || v == "off") { parsed = false; return true; }
            parsed = false;
            return false;
        }

        private static bool TryParseDoubleValue(string value, out double parsed)//20260401add
        {
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) return true;
            if (double.TryParse(value.Replace(".", Program.Decsep), NumberStyles.Float, CultureInfo.CurrentCulture, out parsed)) return true;
            return double.TryParse(value, out parsed);
        }

        /// <summary>
        /// Read the temporarily stored vertical concentration file
        /// </summary>
        public void Read3DTempConcentrations()
        {
            bool ok = true;
            try
            {
                string fname = "Vertical_Concentrations.tmp";

                using (FileStream zipToOpen = new FileStream(fname, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    using (BufferedStream bs = new BufferedStream(zipToOpen, 32768))
                    {
                        using (ZipArchive archive = new ZipArchive(bs, ZipArchiveMode.Read))
                        {
                            string filename = archive.Entries[0].FullName;
                            using (BinaryReader rb = new BinaryReader(archive.Entries[0].Open()))
                            //using (BinaryReader rb = new BinaryReader(File.Open("Vertical_Concentrations.tmp", FileMode.Open))) // read ggeom.asc binary mode
                            {
                                int ff = 0;
                                // check, if temp field matches to the recent computation
                                if (rb.ReadInt32() != Program.NII)
                                {
                                    ff = 1;
                                    ok = false;
                                }
                                if (rb.ReadInt32() != Program.NJJ)
                                {
                                    ff = 2;
                                    ok = false;
                                }
                                if (rb.ReadInt32() != Program.NKK_Transient)
                                {
                                    ff = 3;
                                    ok = false;
                                }
                                if (rb.ReadDouble() != Program.GralWest)
                                {
                                    ff = 4;
                                    ok = false;
                                }
                                if (rb.ReadDouble() != Program.GralEast)
                                {
                                    ff = 5;
                                    ok = false;
                                }
                                if (rb.ReadDouble() != Program.GralSouth)
                                {
                                    ff = 5;
                                    ok = false;
                                }
                                if (rb.ReadDouble() != Program.GralNorth)
                                {
                                    ff = 6;
                                    ok = false;
                                }

                                if (rb.ReadSingle() != Program.DXK)
                                {
                                    ff = 7;
                                    ok = false;
                                }

                                int LastIWET = rb.ReadInt32(); // check if actual starting disp. situation and temp disp. situation match
                                int tempCounter = rb.ReadInt32(); // the number of summarized situations

                                if (Math.Abs(LastIWET - Program.IWETstart) > 24)
                                {
                                    if (Program.TransientTempFileDelete) //continue, if transient files are not deleted
                                    {
                                        ff = 8;
                                        ok = false;
                                    }
                                }

                                if (ok) // then read the data
                                {
                                    for (int j = 1; j <= Program.NJJ + 1; j++)
                                    {
                                        for (int i = 1; i <= Program.NII + 1; i++)
                                        {
                                            int minindex = rb.ReadInt32();
                                            if (minindex > -1)
                                            {
                                                int maxindex = rb.ReadInt32();
                                                if (maxindex >= minindex)
                                                {
                                                    for (int k = minindex; k <= maxindex; k++)
                                                    {
                                                        Program.ConzSsum[i][j][k] = rb.ReadSingle();
                                                    } // loop over vertical layers with concentration values
                                                }
                                            }
                                        }
                                    }

                                    Program.ConzSumCounter = tempCounter;
                                    string err = "Reading Vertical_Concentrations.tmp successful";
                                    Console.WriteLine(err);
                                    ProgramWriters.LogfileGralCoreWrite(err);
                                }
                                else
                                {
                                    Program.ConzSumCounter = 0;
                                    if (ff == 8)
                                    {
                                        string err = "Reading Vertical_Concentrations.tmp failed nr. " + ff.ToString();
                                        Console.WriteLine(err);
                                        ProgramWriters.LogfileGralCoreWrite(err);
                                        err = "Saved disp. situation: " + tempCounter.ToString() +
                                            "  recent disp. situation: " + Program.IWETstart.ToString();
                                        Console.WriteLine(err);
                                        ProgramWriters.LogfileGralCoreWrite(err);
                                    }

                                }

                            } // binary reader
                        } // ZIP
                    } // Buffered stream
                } // FileStream

            }
            catch
            {
                // if an error occurs, delete the field and set counter to 0
                for (int k = 1; k < Program.NKK_Transient; k++)
                {
                    for (int j = 1; j <= Program.NJJ + 1; j++)
                    {
                        for (int i = 1; i <= Program.NII + 1; i++)
                        {
                            Program.ConzSsum[i][j][k] = 0;
                        }
                    }
                } // loop over vertical layers
                Program.ConzSumCounter = 0;
            } // catch
        }

        /// <summary>
        /// Read the temporarily saved transient concentration file
        /// </summary>	
        public int ReadTransientConcentrations(string fname)
        {
            bool ok = true;
            int LastIWET = 0;
            try
            {
                using (FileStream zipToOpen = new FileStream(fname, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    using (BufferedStream bs = new BufferedStream(zipToOpen, 32768))
                    {
                        using (ZipArchive archive = new ZipArchive(bs, ZipArchiveMode.Read))
                        {
                            string filename = archive.Entries[0].FullName;
                            using (BinaryReader rb = new BinaryReader(archive.Entries[0].Open()))
                            {
                                string error = string.Empty;
                                // check, if temp field matches to the recent computation
                                if (rb.ReadInt32() != Program.NII)
                                {
                                    ok = false;
                                    error = "Number of horizontal cells (x) has been changed";
                                }
                                if (rb.ReadInt32() != Program.NJJ)
                                {
                                    ok = false;
                                    error += " Number of vertical cells (y) has been changed";
                                }
                                if (rb.ReadInt32() != Program.NKK_Transient)
                                {
                                    ok = false;
                                    error += " Number of vertical cells had been changed";
                                }
                                if (rb.ReadDouble() != Program.GralWest)
                                {
                                    ok = false;
                                    error += " Western bound of GRAL domain has been changed";
                                }
                                if (rb.ReadDouble() != Program.GralEast)
                                {
                                    ok = false;
                                    error += " Eastern bound of GRAL domain has been changed";
                                }
                                if (rb.ReadDouble() != Program.GralSouth)
                                {
                                    ok = false;
                                    error += " Southern bound of GRAL domain has been changed";
                                }
                                if (rb.ReadDouble() != Program.GralNorth)
                                {
                                    ok = false;
                                    error += " Northern bound of GRAL domain has been changed";
                                }

                                if (rb.ReadSingle() != Program.DXK)
                                {
                                    ok = false;
                                    error += " Horizontal grid size has been changed";
                                }

                                LastIWET = rb.ReadInt32(); // check if actual starting disp. situation and temp disp. situation match
                                int SG_COUNT = rb.ReadInt32(); // the number of Source groups

                                if (SG_COUNT != Program.SourceGroups.Count)
                                {
                                    ok = false;
                                }

                                if (ok) // then read the data
                                {
                                    for (int j = 1; j <= Program.NJJ + 1; j++)
                                    {
                                        for (int i = 1; i <= Program.NII + 1; i++)
                                        {
                                            for (int IQ = 0; IQ < Program.SourceGroups.Count; IQ++)
                                            {
                                                int minindex = rb.ReadInt32();
                                                int maxindex = rb.ReadInt32();
                                                if (minindex > -1 && maxindex >= minindex)
                                                {
                                                    for (int k = minindex; k <= maxindex; k++)
                                                    {
                                                        TransientPresets.GetWritableCell(Program.Conz4d, i, j, k)[IQ] = rb.ReadSingle();
                                                    } // loop over vertical layers with concentration values
                                                }
                                            }
                                        }
                                    }

                                    // read emission per source group
                                    for (int IQ = 0; IQ < Program.SourceGroups.Count; IQ++)
                                    {
                                        Program.EmissionPerSG[IQ] = rb.ReadDouble();
                                    }

                                    string err = "Reading Transient_Concentrations.tmp successful! Already calculated emission rates:";
                                    Console.WriteLine(err);
                                    ProgramWriters.LogfileGralCoreWrite(err);
                                    //Write already calculated emission rate
                                    ProgramWriters.ShowEmissionRate();
                                }
                                else
                                {
                                    Console.WriteLine(error);
                                    ProgramWriters.LogfileGralCoreWrite(error);
                                }

                            } // binary reader
                        } // ZIP
                    } // Buffered Stream
                } // FileStream

            }
            catch
            {
                ok = false;
            } // catch

            if (ok == false)
            {
                LastIWET = 0;
            }
            else
            {
                LastIWET++; // continue with next situation
            }
            return LastIWET;
        }

        /// <summary>
        /// Read all Time Series files for Source Parameters
        /// </summary> 
        public void ReadSourceTimeSeries()
        {
            ReadSourceTimeSeries RSTS = new ReadSourceTimeSeries();
            Console.WriteLine("");

            string Filename = "TimeSeriesPointSourceVel.txt";
            if (RSTS.ReadTimeSeries(ref Program.PS_TimeSerVelValues, Filename))
            {
                string Info = "Reading TimeSeriesPointSourceVel.txt successful; mean exit velocities [m/s]: " + MeanTimeSeriesValue(ref Program.PS_TimeSerVelValues);
                Console.WriteLine(Info);
                ProgramWriters.LogfileGralCoreWrite(Info);
            }

            Filename = "TimeSeriesPointSourceTemp.txt";
            if (RSTS.ReadTimeSeries(ref Program.PS_TimeSerTempValues, Filename))
            {
                string Info = "Reading TimeSeriesPointSourceTemp.txt successful; mean exit temperatures [D°C]: " + MeanTimeSeriesValue(ref Program.PS_TimeSerTempValues);
                Console.WriteLine(Info);
                ProgramWriters.LogfileGralCoreWrite(Info);
            }

            Filename = "TimeSeriesPortalSourceVel.txt";
            if (RSTS.ReadTimeSeries(ref Program.TS_TimeSerVelValues, Filename))
            {
                string Info = "Reading TimeSeriesPortalSourceVel.txt successful; mean exit velocities [m/s]: " + MeanTimeSeriesValue(ref Program.TS_TimeSerVelValues);
                Console.WriteLine(Info);
                ProgramWriters.LogfileGralCoreWrite(Info);
            }

            Filename = "TimeSeriesPortalSourceTemp.txt";
            if (RSTS.ReadTimeSeries(ref Program.TS_TimeSerTempValues, Filename))
            {
                string Info = "Reading TimeSeriesPortalSourceTemp.txt successful; mean exit temperatures [D°C]: " + MeanTimeSeriesValue(ref Program.TS_TimeSerTempValues);
                Console.WriteLine(Info);
                ProgramWriters.LogfileGralCoreWrite(Info);
            }
        }

        /// <summary>
        /// Calculate mean value of each TimeSeries column and return string with all values
        /// </summary> 
        private string MeanTimeSeriesValue(ref List<TimeSeriesColumn> TimeSeries)
        {
            string result = string.Empty;
            foreach (TimeSeriesColumn _val in TimeSeries)
            {
                double sum = 0;
                for (int i = 0; i < _val.Value.Length; i++)
                {
                    sum += _val.Value[i];
                    //Console.Write(sum+"/");
                }
                if (_val.Value.Length > 1)
                {
                    sum = sum /(_val.Value.Length - 1);
                    //Console.Write(sum+"/");
                    result += Math.Round(sum, 2).ToString() + "\t";
                }
                else
                {
                    result += "0" + "\t";
                }
            }
            return result;
        }

        /// <summary>
        /// Check, if the file "KeepAndReadTransientTempFiles.dat" exist and read TempFileInterval
        /// </summary> 
        public void ReadKeepAndDeleteTransientTempFiles()
        {
            if (File.Exists("KeepAndReadTransientTempFiles.dat"))
            {
                //do not delete transient temp files if this file exist and force to read transient temp files and do not override the first weather situation 
                Program.TransientTempFileDelete = false;
                try
                {
                    using (StreamReader reader = new StreamReader("KeepAndReadTransientTempFiles.dat"))
                    {
                        string text = reader.ReadLine();
                        int temp = 24;
                        if (int.TryParse(text, out temp))
                        {
                            Program.TransientTempFileInterval = temp;
                            Console.WriteLine("Reading KeepAndReadTransientTempFiles.dat successful");
                        }
                    }
                }
                catch { }
            }
        }
    }
}
