using JortPob.Common;
using Microsoft.Data.Sqlite;
using Microsoft.Scripting.Utils;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using static JortPob.SoundManager;

namespace JortPob
{
    public class SoundBank
    {
        private readonly SoundBankGlobals globals;
        public readonly List<Sound> sounds;

        public SoundBank(SoundBankGlobals globals)
        {
            this.globals = globals;
            sounds = new();
        }


        // Returns the row id of the sound you add
        public int AddSound(string file, int dialogInfo, string transcript)
        {
            uint[] ids = globals.GetEventBnkId();

            Sound sound = new(dialogInfo, ids[0], ids[1], ids[2], transcript, file, globals.NextSourceId());
            sounds.Add(sound);

            return (int)ids[0];
        }

        // Same as above but we set a specific rowId to use. For split text talks
        public int AddSound(string file, int dialogInfo, string transcript, uint rowId)
        {
            byte[] playCallBytes = Encoding.ASCII.GetBytes($"Play_v{rowId.ToString("D8")}0".ToLower());
            byte[] stopCallBytes = Encoding.ASCII.GetBytes($"Stop_v{rowId.ToString("D8")}0".ToLower());
            uint playCallId = Utility.FNV1_32(playCallBytes);
            uint stopCallId = Utility.FNV1_32(stopCallBytes);

            Sound sound = new(dialogInfo, rowId, playCallId, stopCallId, transcript, file, globals.NextSourceId());
            sounds.Add(sound);

            return (int)rowId;
        }

        public int AddSound(SoundBank.Sound snd)
        {
            sounds.Add(snd);
            return (int)snd.row;
        }

        /* Generates and writes the SQLite .db for a vc###.bnk and copies wems
         * to relevant directorys. The actual .bnk export happens in
         * SoundManager.Write() via bnk-edit so it can run in parallel with
         * the main + music banks.
         *
         * From-scratch write: we pull the per-object JSON shape from the
         * existing bnk_template.json (which has BKHD + 5 template HIRC objs +
         * attenuation + mixer + master) and translate each into one SQLite
         * row. No JSON file is produced — the .db is the canonical artifact.
         */
        public Dictionary<uint, string> WriteSources(int id)
        {
            Dictionary<uint, string> wemsToWrite = new();

            string dir = Path.Combine(Const.OUTPUT_PATH, "sd", "enus");

            string bnkDbPath = Path.Combine(dir, $"vc{id:D3}", "soundbank.db");
            string bnkPath = Path.Combine(dir, $"vc{id:D3}.bnk");

            if(Const.DEBUG_REUSE_FILES && File.Exists(bnkPath)) { return new(); } // if debug_reuse is on, skip if file already created

            JsonNode json = JsonNode.Parse(File.ReadAllText(Utility.ResourcePath(@"sound\bnk_template.json")));
            JsonArray sections = json["sections"].AsArray();
            JsonNode BKHD = sections[0]["body"]["BKHD"];
            JsonNode HIRC = sections[1]["body"]["HIRC"];
            JsonArray objects = HIRC["objects"].AsArray();

            List<JsonNode> sources = new(), mixers = new(), events = new();

            JsonNode templatePlay = objects[0]; objects.RemoveAt(0);
            JsonNode templatePlayCall = objects[0]; objects.RemoveAt(0);
            JsonNode templateStop = objects[0]; objects.RemoveAt(0);
            JsonNode templateStopCall = objects[0]; objects.RemoveAt(0);
            JsonNode templateData = objects[0]; objects.RemoveAt(0);

            JsonNode attenuation = objects[0]; objects.RemoveAt(0);
            JsonNode mixer = objects[0]; objects.RemoveAt(0);
            JsonNode master = objects[0]; objects.RemoveAt(0);

            BKHD["bank_id"] = globals.NextHeaderId();
            master["id"]["Hash"] = globals.NextBnkId();
            mixer["id"]["Hash"] = globals.NextBnkId();
            attenuation["id"]["Hash"] = globals.NextBnkId();


            master["body"]["ActorMixer"]["children"]["items"].AsArray().Add((uint)mixer["id"]["Hash"]);
            mixer["body"]["ActorMixer"]["node_base_params"]["direct_parent_id"] = (uint)master["id"]["Hash"];
            master["body"]["ActorMixer"]["node_base_params"]["node_initial_params"]["prop_initial_values"].AsArray()[3]["AttenuationID"] = (uint)attenuation["id"]["Hash"];

            //master["body"]["ActorMixer"]["node_base_params"]["override_bus_id"] = (uint)0;   // unk ass fields
            //mixer["body"]["ActorMixer"]["node_base_params"]["override_bus_id"] = (uint)0;

            mixers.Add(attenuation);
            mixers.Add(mixer);
            mixers.Add(master);

            foreach (Sound sound in sounds)
            {
                JsonNode soundPlayEvent = templatePlay.DeepClone();
                JsonNode soundPlayCall = templatePlayCall.DeepClone();
                JsonNode soundStopEvent = templateStop.DeepClone();
                JsonNode soundStopCall = templateStopCall.DeepClone();
                JsonNode soundData = templateData.DeepClone();

                uint sourceId = sound.source;
                soundData["id"]["Hash"] = globals.NextBnkId();
                soundData["body"]["Sound"]["bank_source_data"]["media_information"]["source_id"] = sourceId;
                soundData["body"]["Sound"]["node_base_params"]["direct_parent_id"] = (uint)mixer["id"]["Hash"];
                mixer["body"]["ActorMixer"]["children"]["items"].AsArray().Add((uint)soundData["id"]["Hash"]);

                soundPlayCall["id"]["Hash"] = globals.NextBnkId();
                soundPlayCall["body"]["Action"]["external_id"] = (uint)soundData["id"]["Hash"];
                soundPlayCall["body"]["Action"]["params"]["Play"]["bank_id"] = (uint)BKHD["bank_id"];
                soundStopCall["id"]["Hash"] = globals.NextBnkId();
                soundStopCall["body"]["Action"]["external_id"] = (uint)soundData["id"]["Hash"];

                soundPlayEvent["id"]["String"] = $"Play_v{sound.row:D8}0";
                soundPlayEvent["body"]["Event"]["actions"][0] = (uint)soundPlayCall["id"]["Hash"];
                soundStopEvent["id"]["String"] = $"Stop_v{sound.row:D8}0";
                soundStopEvent["body"]["Event"]["actions"][0] = (uint)soundStopCall["id"]["Hash"];

                sources.Add(soundData);
                events.Add(soundPlayCall);
                events.Add(soundStopCall);
                events.Add(soundPlayEvent);
                events.Add(soundStopEvent);

                if (!wemsToWrite.ContainsKey(sourceId)) { wemsToWrite.Add(sourceId, sound.file); }
            }

            // ordering of nodes for from-scratch write: sources first, then
            // mixers (att/mixer/master), then events. Mirrors the legacy
            // JSON-style flow (objects.AddRange(sources/mixers/events)).
            List<JsonNode> allObjects = new();
            allObjects.AddRange(sources);
            allObjects.AddRange(mixers);
            allObjects.AddRange(events);

            /* Write the .db from scratch. */
            Directory.CreateDirectory(Path.GetDirectoryName(bnkDbPath));
            RewwiseDb.DeleteDb(bnkDbPath);

            using (var conn = RewwiseDb.Open(bnkDbPath))
            {
                /* Initialize schema and required PRAGMAs. bnk-edit refuses
                 * to load a .db with the wrong application_id. */
                using (var schemaCmd = conn.CreateCommand())
                {
                    schemaCmd.CommandText =
                        "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;" +
                        "CREATE TABLE IF NOT EXISTS sections (ord INTEGER PRIMARY KEY, magic TEXT NOT NULL, body_json TEXT);" +
                        "CREATE TABLE IF NOT EXISTS hirc_objects (" +
                        "  section_ord INTEGER NOT NULL REFERENCES sections(ord)," +
                        "  ord INTEGER NOT NULL," +
                        "  id_kind TEXT NOT NULL CHECK (id_kind IN ('String','Hash'))," +
                        "  id_value TEXT NOT NULL," +
                        "  id_hash INTEGER NOT NULL," +
                        "  label TEXT," +
                        "  body_kind TEXT NOT NULL," +
                        "  body_type INTEGER NOT NULL," +
                        "  direct_parent INTEGER," +
                        "  override_bus INTEGER," +
                        "  body_json TEXT NOT NULL," +
                        "  PRIMARY KEY (section_ord, ord));" +
                        "CREATE INDEX IF NOT EXISTS hirc_by_id_hash ON hirc_objects(id_hash);" +
                        "CREATE INDEX IF NOT EXISTS hirc_by_label ON hirc_objects(label);" +
                        "CREATE INDEX IF NOT EXISTS hirc_by_kind ON hirc_objects(body_kind);" +
                        "CREATE INDEX IF NOT EXISTS hirc_by_parent ON hirc_objects(direct_parent);" +
                        "CREATE TABLE IF NOT EXISTS wems (id INTEGER PRIMARY KEY, payload BLOB NOT NULL);";
                    schemaCmd.ExecuteNonQuery();
                }
                using (var pragmaCmd = conn.CreateCommand())
                {
                    pragmaCmd.CommandText = $"PRAGMA application_id = {RewwiseDb.APPLICATION_ID}; PRAGMA user_version = {RewwiseDb.SCHEMA_VERSION};";
                    pragmaCmd.ExecuteNonQuery();
                }

                using var tx = conn.BeginTransaction();
                /* sections row 0: BKHD with body_json. */
                JsonNode bkhdWrap = new JsonObject { ["BKHD"] = BKHD.DeepClone() };
                using (var secCmd = conn.CreateCommand())
                {
                    secCmd.Transaction = tx;
                    secCmd.CommandText = "INSERT INTO sections(ord, magic, body_json) VALUES (0, 'BKHD', $b)";
                    secCmd.Parameters.AddWithValue("$b", bkhdWrap.ToJsonString());
                    secCmd.ExecuteNonQuery();
                }
                /* sections row 1: HIRC marker (body_json NULL — its rows live
                 * in hirc_objects). */
                using (var secCmd = conn.CreateCommand())
                {
                    secCmd.Transaction = tx;
                    secCmd.CommandText = "INSERT INTO sections(ord, magic, body_json) VALUES (1, 'HIRC', NULL)";
                    secCmd.ExecuteNonQuery();
                }

                long ord = 0;
                foreach (JsonNode obj in allObjects)
                {
                    var d = RewwiseDb.DescribeTemplateObject(obj);
                    RewwiseDb.InsertHirc(tx, sectionOrd: 1, ord: ord++,
                                         d.idKind, d.idValue, d.idHash, d.label,
                                         d.bodyKind, d.bodyType,
                                         d.directParent, d.overrideBus,
                                         d.bodyJson);
                }

                tx.Commit();
            }

            return wemsToWrite;
        }

        public class Sound
        {
            public readonly int dialogInfo; // id from dialoginfo we use for quicker searching when adding wems
            public readonly uint row, play, stop, source;   // source is wem id
            public readonly string transcript, file;        // wem file
            public Sound(int dialogInfo, uint row, uint play, uint stop, string transcript, string file, uint source)
            {
                this.dialogInfo = dialogInfo;
                this.row = row;
                this.play = play;
                this.stop = stop;
                this.transcript = transcript;
                this.file = file;
                this.source = source;
            }
        }
    }
}
