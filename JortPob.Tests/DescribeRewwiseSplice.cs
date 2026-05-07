using JortPob.Common;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace JortPob.Tests
{
    /// <summary>
    /// End-to-end verification of the SQLite splice path against the rewwise
    /// smoke fixture. Mirrors the bench-sqlite + bench-compare flow so we can
    /// confirm our C# port produces byte-identical output to the reference.
    ///
    /// Skips silently if the fixture isn't present so the test can live in
    /// the suite even on machines without the rewwise repo checked out.
    /// </summary>
    [TestClass]
    public sealed class DescribeRewwiseSplice
    {
        // Fixture from the rewwise-sqllite repo. ~30k HIRC objects.
        private const string FixtureBnk = @"C:\Users\Niaz\rewwise-sqllite\smoke-large.bnk";
        private const string FixtureDb = @"C:\Users\Niaz\rewwise-sqllite\smoke-large.db";
        private const string ReferenceBnk = @"C:\Users\Niaz\rewwise-sqllite\smoke-sqlite-1000.bnk";
        // Master mixer hash for the smoke fixture.
        private const uint MasterMixerHash = 2731934185u;
        private const int N = 1000;

        [TestMethod]
        public void Splice1000SoundsByteIdenticalToReference()
        {
            if (!File.Exists(FixtureBnk) || !File.Exists(ReferenceBnk))
            {
                Assert.Inconclusive("rewwise smoke fixture not present");
                return;
            }

            // Working copy of the cached db so we don't disturb the source.
            string scratchDir = Path.Combine(Path.GetTempPath(), "jortpob-rewwise-test");
            Directory.CreateDirectory(scratchDir);
            string workingDb = Path.Combine(scratchDir, "smoke-test.db");
            string outBnk = Path.Combine(scratchDir, "smoke-test.bnk");

            // Use a fresh import so we don't carry stale state from previous runs.
            RewwiseDb.DeleteDb(workingDb);
            if (File.Exists(FixtureDb)) { File.Copy(FixtureDb, workingDb, true); }
            else { RewwiseDb.ImportBnk(FixtureBnk, workingDb, cacheable: false); }

            using (var conn = RewwiseDb.Open(workingDb))
            using (var tx = conn.BeginTransaction())
            {
                /* Mirror bench-sqlite's mixer patch + N×6 INSERT. */
                string mixerJson = RewwiseDb.SelectBodyJson(conn, MasterMixerHash);
                Assert.IsNotNull(mixerJson, "Master mixer not found in fixture .db");
                JsonNode mixerBody = JsonNode.Parse(mixerJson);
                JsonArray children = mixerBody["ActorMixer"]["children"]["items"].AsArray();

                var (sectionOrd, nextOrd) = RewwiseDb.HircSectionAndNextOrd(tx);

                uint wemSeq = 900_000_000u;
                for (uint i = 0; i < N; i++)
                {
                    var ns = MakeNewSound(i, MasterMixerHash, wemSeq++);
                    children.Add(ns.scId);
                    foreach (JsonNode obj in ns.objects)
                    {
                        var d = RewwiseDb.DescribeTemplateObject(obj);
                        RewwiseDb.InsertHirc(tx, sectionOrd, nextOrd++,
                                             d.idKind, d.idValue, d.idHash, d.label,
                                             d.bodyKind, d.bodyType,
                                             d.directParent, d.overrideBus,
                                             d.bodyJson);
                    }
                }
                /* Sort + commit. */
                SillyJsonUtils.SortUInt(children);
                mixerBody["ActorMixer"]["children"]["count"] = children.Count;
                RewwiseDb.UpdateBodyJson(tx, MasterMixerHash, mixerBody.ToJsonString());
                tx.Commit();
            }

            RewwiseDb.ExportBnk(workingDb, outBnk);

            byte[] expected = File.ReadAllBytes(ReferenceBnk);
            byte[] actual = File.ReadAllBytes(outBnk);
            Assert.AreEqual(expected.Length, actual.Length,
                $"file size mismatch: expected={expected.Length} actual={actual.Length}");
            Assert.IsTrue(expected.SequenceEqual(actual),
                "byte-by-byte mismatch between our SQLite splice and bench-sqlite reference");
        }

        /// <summary>
        /// Times the LEGACY JortPob path (bnk2json decompile + JsonNode round-trip
        /// + bnk2json recompile) against the NEW SQLite path (bnk2sqlite cached +
        /// surgical Microsoft.Data.Sqlite splice + bnk-edit export) on the same
        /// 30k-object smoke fixture, asserting both paths produce byte-identical
        /// output and reporting per-phase timings + speedup.
        ///
        /// This is the C#-side end-to-end measurement of the rewwise refactor's
        /// payoff for the JortPob-shaped workflow.
        /// </summary>
        [TestMethod]
        public void BenchmarkLegacyVsSqlitePath()
        {
            if (!File.Exists(FixtureBnk))
            {
                Assert.Inconclusive("rewwise smoke fixture not present");
                return;
            }

            string scratchDir = Path.Combine(Path.GetTempPath(), "jortpob-bench-legacy-vs-sqlite");
            if (Directory.Exists(scratchDir)) { Directory.Delete(scratchDir, true); }
            Directory.CreateDirectory(scratchDir);

            // Generate the same N synthetic subgraphs both paths will splice in.
            // Same generator the byte-equality test uses, so any difference comes
            // strictly from the storage layer — not from object content.
            var subgraphs = new NewSound[N];
            uint wemSeq = 900_000_000u;
            for (uint i = 0; i < N; i++) { subgraphs[i] = MakeNewSound(i, MasterMixerHash, wemSeq++); }

            var legacy = MeasureLegacyPath(FixtureBnk, subgraphs, Path.Combine(scratchDir, "legacy"));
            var modern = MeasureSqlitePath(FixtureBnk, FixtureDb, subgraphs, Path.Combine(scratchDir, "sqlite"));

            // Byte-equality between the two paths — the comparison is only
            // meaningful if both produce the same .bnk.
            byte[] oldBytes = File.ReadAllBytes(legacy.outBnk);
            byte[] newBytes = File.ReadAllBytes(modern.outBnk);
            Assert.AreEqual(oldBytes.Length, newBytes.Length,
                $"byte count mismatch: legacy={oldBytes.Length} sqlite={newBytes.Length}");
            Assert.IsTrue(oldBytes.SequenceEqual(newBytes),
                "byte-by-byte mismatch between legacy and SQLite paths");

            // Persist results to a known path; MSTest's console capture is finicky.
            string reportPath = Path.Combine(Path.GetTempPath(), "jortpob-bench-report.txt");
            using (var w = new StreamWriter(reportPath, append: false))
            {
                w.WriteLine();
                w.WriteLine($"=== LEGACY (bnk2json round-trip + JsonNode patch + bnk2json) — N={N} ===");
                foreach (var (name, ms) in legacy.phases) { w.WriteLine($"  {name,-34} {ms,8} ms"); }
                w.WriteLine($"  {"TOTAL",-34} {legacy.totalMs,8} ms");
                w.WriteLine();
                w.WriteLine($"=== SQLite (bnk2sqlite cached + Microsoft.Data.Sqlite splice + bnk-edit export) — N={N} ===");
                foreach (var (name, ms) in modern.phases) { w.WriteLine($"  {name,-34} {ms,8} ms"); }
                w.WriteLine($"  {"TOTAL",-34} {modern.totalMs,8} ms");
                w.WriteLine();
                double speedup = (double)legacy.totalMs / Math.Max(1, modern.totalMs);
                w.WriteLine($"Speedup: {speedup:F2}× faster ({legacy.totalMs} ms → {modern.totalMs} ms)");
                w.WriteLine();
            }
            // Also try Trace and Console for the test runner that actually shows them.
            foreach (var line in File.ReadAllLines(reportPath)) { Console.WriteLine(line); Trace.WriteLine(line); }
        }

        private record PhaseRun(string outBnk, List<(string name, long ms)> phases, long totalMs);

        private static PhaseRun MeasureLegacyPath(string smokeBnk, NewSound[] subgraphs, string workDir)
        {
            Directory.CreateDirectory(workDir);
            string bnkCopy = Path.Combine(workDir, "smoke-large.bnk");
            string unpackDir = Path.Combine(workDir, "smoke-large");
            string jsonPath = Path.Combine(unpackDir, "soundbank.json");
            string outputBnk = Path.Combine(workDir, "smoke-large.created.bnk");

            var phases = new List<(string, long)>();
            var totalSw = Stopwatch.StartNew();

            // Phase 1: copy stock bnk + bnk2json decompile (this is what JortPob
            // shells out to today on every build; it's the slow first half).
            var sw = Stopwatch.StartNew();
            File.Copy(smokeBnk, bnkCopy);
            RunProcess(BnkToolPath("bnk2json.exe"), $"\"{bnkCopy}\"");
            phases.Add(("bnk2json decompile", sw.ElapsedMilliseconds));

            // Phase 2: read JSON file + JsonNode.Parse (the 50 MB allocation).
            sw.Restart();
            string jsonText = File.ReadAllText(jsonPath);
            JsonNode? json = JsonNode.Parse(jsonText);
            phases.Add(("read + JsonNode.Parse", sw.ElapsedMilliseconds));

            // Phase 3: linear scan ~30k objects for the master mixer.
            sw.Restart();
            JsonArray hircObjects = json!["sections"]![1]!["body"]!["HIRC"]!["objects"]!.AsArray();
            JsonNode? mixer = null;
            foreach (var obj in hircObjects)
            {
                var h = obj?["id"]?["Hash"];
                if (h != null && h.GetValue<uint>() == MasterMixerHash) { mixer = obj; break; }
            }
            Assert.IsNotNull(mixer, "master mixer not found in fixture");
            phases.Add(("linear scan for mixer", sw.ElapsedMilliseconds));

            // Phase 4: clone N×6 new objects, append, sort children, update counts.
            sw.Restart();
            JsonArray children = mixer["body"]!["ActorMixer"]!["children"]!["items"]!.AsArray();
            foreach (var ns in subgraphs)
            {
                children.Add(ns.scId);
                foreach (var obj in ns.objects)
                {
                    // DeepClone simulates the cost JortPob pays cloning template
                    // objects to avoid mutating the canonical templates. Same
                    // ballpark as cloning main_template.json's 6 entries.
                    hircObjects.Add(obj.DeepClone());
                }
            }
            SillyJsonUtils.SortUInt(children);
            json["sections"]![1]!["body"]!["HIRC"]!["object_count"] = hircObjects.Count;
            mixer["body"]!["ActorMixer"]!["children"]!["count"] = children.Count;
            phases.Add(("clone + append + sort", sw.ElapsedMilliseconds));

            // Phase 5: ToJsonString of the whole tree + write the 50 MB back to disk.
            sw.Restart();
            string newJsonText = json.ToJsonString();
            File.WriteAllText(jsonPath, newJsonText);
            phases.Add(("ToJsonString + write", sw.ElapsedMilliseconds));

            // Phase 6: bnk2json recompile (the slow second half).
            sw.Restart();
            RunProcess(BnkToolPath("bnk2json.exe"), $"\"{unpackDir}\"");
            phases.Add(("bnk2json recompile", sw.ElapsedMilliseconds));

            totalSw.Stop();
            return new PhaseRun(outputBnk, phases, totalSw.ElapsedMilliseconds);
        }

        private static PhaseRun MeasureSqlitePath(string smokeBnk, string smokeDb, NewSound[] subgraphs, string workDir)
        {
            Directory.CreateDirectory(workDir);
            string workingDb = Path.Combine(workDir, "smoke.db");
            string outputBnk = Path.Combine(workDir, "smoke.created.bnk");

            var phases = new List<(string, long)>();
            var totalSw = Stopwatch.StartNew();

            // Phase 1: copy cached .db (or import if first run) — the import is
            // the moral equivalent of bnk2json's decompile, but happens once
            // per stock-bank-version, not per build.
            var sw = Stopwatch.StartNew();
            if (File.Exists(smokeDb)) { File.Copy(smokeDb, workingDb); }
            else { RewwiseDb.ImportBnk(smokeBnk, workingDb, cacheable: false); }
            phases.Add(("copy cached .db (warm)", sw.ElapsedMilliseconds));

            // Phase 2: open + tx + SELECT mixer body + parse small JsonNode +
            // INSERT N×6 rows + UPDATE mixer + COMMIT, all in one transaction.
            sw.Restart();
            using (var conn = RewwiseDb.Open(workingDb))
            using (var tx = conn.BeginTransaction())
            {
                string mixerJson = RewwiseDb.SelectBodyJson(conn, MasterMixerHash);
                JsonNode mixerBody = JsonNode.Parse(mixerJson)!;
                JsonArray children = mixerBody["ActorMixer"]!["children"]!["items"]!.AsArray();
                var (sectionOrd, nextOrd) = RewwiseDb.HircSectionAndNextOrd(tx);

                foreach (var ns in subgraphs)
                {
                    children.Add(ns.scId);
                    foreach (var obj in ns.objects)
                    {
                        var d = RewwiseDb.DescribeTemplateObject(obj);
                        RewwiseDb.InsertHirc(tx, sectionOrd, nextOrd++,
                                             d.idKind, d.idValue, d.idHash, d.label,
                                             d.bodyKind, d.bodyType,
                                             d.directParent, d.overrideBus,
                                             d.bodyJson);
                    }
                }
                SillyJsonUtils.SortUInt(children);
                mixerBody["ActorMixer"]!["children"]!["count"] = children.Count;
                RewwiseDb.UpdateBodyJson(tx, MasterMixerHash, mixerBody.ToJsonString());
                tx.Commit();
            }
            phases.Add(("SQLite splice (mixer + INSERTs)", sw.ElapsedMilliseconds));

            // Phase 3: bnk-edit export — reads .db rows in parallel, runs
            // prepare_export + encode-once, writes final .bnk.
            sw.Restart();
            RewwiseDb.ExportBnk(workingDb, outputBnk);
            phases.Add(("bnk-edit export", sw.ElapsedMilliseconds));

            totalSw.Stop();
            return new PhaseRun(outputBnk, phases, totalSw.ElapsedMilliseconds);
        }

        private static string BnkToolPath(string exe)
        {
            // Find <repo>/JortPob/Resources/tools/Bnk2Json/<exe> by walking up
            // from the test assembly's location.
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 10; i++)
            {
                string candidate = Path.Combine(dir, "JortPob", "Resources", "tools", "Bnk2Json", exe);
                if (File.Exists(candidate)) { return candidate; }
                var parent = Directory.GetParent(dir);
                if (parent == null) { break; }
                dir = parent.FullName;
            }
            throw new FileNotFoundException($"Could not locate {exe} under JortPob/Resources/tools/Bnk2Json");
        }

        private static void RunProcess(string exe, string args)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            if (p.ExitCode != 0)
            {
                string err = p.StandardError.ReadToEnd();
                throw new InvalidOperationException($"{Path.GetFileName(exe)} exited {p.ExitCode}: {err}");
            }
        }

        // -- bench `make_new_sound` ported to C# ---------------------------

        private struct NewSound
        {
            public uint scId;
            public JsonNode[] objects;
        }

        private static NewSound MakeNewSound(uint seq, uint mixerId, uint sourceId)
        {
            string soundLabel = $"Snd_new_{seq:D6}";
            string cntrLabel = $"Cntr_new_{seq:D6}";
            string playActionLabel = $"Action_play_new_{seq:D6}";
            string stopActionLabel = $"Action_stop_new_{seq:D6}";
            string playEventLabel = $"Play_new_{seq:D6}";
            string stopEventLabel = $"Stop_new_{seq:D6}";

            uint soundId = Utility.FNV1_32_String(soundLabel);
            uint cntrId = Utility.FNV1_32_String(cntrLabel);
            uint playActionId = Utility.FNV1_32_String(playActionLabel);
            uint stopActionId = Utility.FNV1_32_String(stopActionLabel);

            return new NewSound
            {
                scId = cntrId,
                objects = new JsonNode[]
                {
                    HircObj("Sound", soundLabel, SoundBodyInner(cntrId, sourceId)),
                    HircObj("RandomSequenceContainer", cntrLabel, RanSeqBodyInner(mixerId, soundId)),
                    HircObj("Action", playActionLabel, ActionPlayBodyInner(cntrId)),
                    HircObj("Action", stopActionLabel, ActionStopBodyInner(cntrId)),
                    HircObj("Event", playEventLabel, EventBodyInner(playActionId)),
                    HircObj("Event", stopEventLabel, EventBodyInner(stopActionId)),
                },
            };
        }

        private static JsonNode HircObj(string kind, string label, JsonNode bodyInner)
        {
            int bodyType = RewwiseDb.BodyTypeForKind[kind];
            return new JsonObject
            {
                ["body_type"] = bodyType,
                ["size"] = 0,
                ["id"] = new JsonObject { ["String"] = label },
                ["body"] = new JsonObject { [kind] = bodyInner },
            };
        }

        private static JsonNode SoundBodyInner(uint parentId, uint sourceId)
        {
            return new JsonObject
            {
                ["bank_source_data"] = new JsonObject
                {
                    ["plugin"] = "PCM",
                    ["source_type"] = "Embedded",
                    ["media_information"] = new JsonObject
                    {
                        ["source_id"] = sourceId,
                        ["in_memory_media_size"] = 0,
                        ["source_flags"] = 0,
                    },
                    ["params_size"] = 0,
                    ["params"] = "",
                },
                ["node_base_params"] = NodeBaseParams(parentId),
            };
        }

        private static JsonNode RanSeqBodyInner(uint parentId, uint onlyChild)
        {
            return new JsonObject
            {
                ["node_base_params"] = NodeBaseParams(parentId),
                ["loop_count"] = 0,
                ["loop_mod_min"] = 0,
                ["loop_mod_max"] = 0,
                ["transition_time"] = 0.0,
                ["transition_time_mod_min"] = 0.0,
                ["transition_time_mod_max"] = 0.0,
                ["avoid_repeat_count"] = 0,
                ["transition_mode"] = 0,
                ["random_mode"] = 0,
                ["mode"] = 0,
                ["flags"] = 0,
                ["children"] = new JsonObject { ["count"] = 1, ["items"] = new JsonArray { onlyChild } },
                ["playlist"] = new JsonObject { ["count"] = 0, ["items"] = new JsonArray() },
            };
        }

        private static JsonNode ActionPlayBodyInner(uint target)
        {
            return new JsonObject
            {
                ["action_type"] = 0x0403,
                ["external_id"] = target,
                ["is_bus"] = 0,
                ["prop_bundle"] = new JsonArray(),
                ["ranged_modifiers"] = new JsonObject { ["count"] = 0, ["entries"] = new JsonArray() },
                ["params"] = new JsonObject
                {
                    ["Play"] = new JsonObject { ["fade_curve"] = 0, ["bank_id"] = 0 },
                },
            };
        }

        private static JsonNode ActionStopBodyInner(uint target)
        {
            return new JsonObject
            {
                ["action_type"] = 0x0102,
                ["external_id"] = target,
                ["is_bus"] = 0,
                ["prop_bundle"] = new JsonArray(),
                ["ranged_modifiers"] = new JsonObject { ["count"] = 0, ["entries"] = new JsonArray() },
                ["params"] = new JsonObject
                {
                    ["StopE"] = new JsonObject
                    {
                        ["stop"] = new JsonObject { ["flags1"] = 0, ["flags2"] = 0 },
                        ["except"] = new JsonObject { ["count"] = 0, ["exceptions"] = new JsonArray() },
                    },
                },
            };
        }

        private static JsonNode EventBodyInner(uint actionId)
        {
            return new JsonObject
            {
                ["action_count"] = 1,
                ["actions"] = new JsonArray { actionId },
            };
        }

        private static JsonNode NodeBaseParams(uint parentId)
        {
            return new JsonObject
            {
                ["node_initial_fx_parameters"] = new JsonObject
                {
                    ["is_override_parent_fx"] = 0,
                    ["fx_chunk_count"] = 0,
                    ["fx_bypass_bits"] = 0,
                    ["fx_chunks"] = new JsonArray(),
                },
                ["override_attachment_params"] = 0,
                ["override_bus_id"] = 0,
                ["direct_parent_id"] = parentId,
                ["unknown_flags"] = 0,
                ["node_initial_params"] = new JsonObject
                {
                    ["prop_initial_values"] = new JsonArray(),
                    ["prop_ranged_modifiers"] = new JsonObject { ["count"] = 0, ["entries"] = new JsonArray() },
                },
                ["positioning_params"] = PositioningParams(),
                ["aux_params"] = AuxParams(),
                ["adv_settings_params"] = AdvSettingsParams(),
                ["state_chunk"] = new JsonObject
                {
                    ["state_property_count"] = 0,
                    ["state_property_info"] = new JsonArray(),
                    ["state_group_count"] = 0,
                    ["state_group_chunks"] = new JsonArray(),
                },
                ["initial_rtpc"] = new JsonObject { ["count"] = 0, ["rtpcs"] = new JsonArray() },
            };
        }

        private static JsonNode PositioningParams() => new JsonObject
        {
            ["unk1"] = false,
            ["three_dimensional_position_type"] = "Emitter",
            ["speaker_panning_type"] = "DirectSpeakerAssignment",
            ["listener_relative_routing"] = false,
            ["override_parent"] = false,
            ["unk2"] = false,
            ["enable_diffraction"] = false,
            ["hold_listener_orientation"] = false,
            ["hold_emitter_position_and_orientation"] = false,
            ["enable_attenuation"] = false,
            ["three_dimensional_spatialization_mode"] = "None",
            ["path_mode"] = "StepSequence",
            ["transition_time"] = 0,
            ["vertex_count"] = 0,
            ["vertices"] = new JsonArray(),
            ["path_list_item_count"] = 0,
            ["path_list_item_offsets"] = new JsonArray(),
            ["three_dimensional_automation_params"] = new JsonArray(),
        };

        private static JsonNode AuxParams() => new JsonObject
        {
            ["unk1"] = false, ["unk2"] = false, ["unk3"] = false,
            ["override_reflections_aux_bus"] = false,
            ["has_aux"] = false,
            ["override_user_aux_sends"] = false,
            ["unk4"] = 0,
            ["aux1"] = 0, ["aux2"] = 0, ["aux3"] = 0, ["aux4"] = 0,
            ["reflections_aux_bus"] = 0,
        };

        private static JsonNode AdvSettingsParams() => new JsonObject
        {
            ["unk1"] = false, ["unk2"] = false, ["unk3"] = false,
            ["is_virtual_voices_opt_override_parent"] = false,
            ["ignore_parent_maximum_instances"] = false,
            ["unk4"] = false,
            ["use_virtual_behavior"] = false,
            ["kill_newest"] = false,
            ["virtual_queue_behavior"] = "PlayFromBeginning",
            ["max_instance_count"] = 0,
            ["below_threshold_behavior"] = "ContinueToPlay",
            ["unk5"] = false, ["unk6"] = false, ["unk7"] = false, ["unk8"] = false,
            ["enable_envelope"] = false,
            ["normalize_loudness"] = false,
            ["override_analysis"] = false,
            ["override_hdr_envelope"] = false,
        };
    }
}
