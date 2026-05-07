using JortPob.Common;
using Microsoft.Data.Sqlite;
using Microsoft.Scripting.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using static JortPob.SoundManager;

namespace JortPob
{
    public class MainSoundBank
    {
        // FNV id of the master ActorMixer in stock cs_main.bnk we splice into.
        private const uint MASTER_MIXER_HASH = 61849273;

        private readonly SoundBankGlobals globals;
        public readonly List<Sound> sounds;

        public MainSoundBank(SoundBankGlobals globals)
        {
            this.globals = globals;
            sounds = new();
        }

        // Returns the row id of the sound you add
        public int AddSound(string record, Sound.Type type, bool loop, bool spatialize, float volume, float pitch, string file)
        {
            if (Const.DEBUG_SKIP_SOUND) { return 5; } // see below

            /* See if this sound has already been added to the bank with the same (or similar enough) settings */
            foreach (Sound s in sounds)
            {
                if(s.IsSame(record, type, loop, spatialize, volume, pitch))
                {
                    return (int)s.id;
                }
            }

            /* Check if sound exists, if it doeesn't then just return some random number */
            if (!File.Exists(file)) { return 5; }  // yes, morrowind has scripts that just point to sound files that don't exist. returning a play id number that will likely do nothing

            /* Setup some paths */
            string wav = Path.Combine(Const.CACHE_PATH, "sound", $"{record}\\{record}.wav");
            string wem = Path.Combine(Const.CACHE_PATH, "sound", $"{record}\\{record}.wem");
            Directory.CreateDirectory(Path.GetDirectoryName(wav));

            /* If wem already created then skip conversion */
            if (!File.Exists(wem))
            {
                /* Some files are mp3 and some are wav. Convert if needed, otherwise just copy paste to cache to get ready for wem conversion */
                if (Path.GetExtension(file).ToLower() == ".mp3") { Audio.MP3toWAV(file, wav); }
                else { File.Copy(file, wav); }

                /* Convert wav to wem */
                Audio.WAVtoWEM(wav);
            }

            /* Create play/stop ids and source id for bnk to use */
            uint[] ids = globals.GetEventBnkId("s");

            Sound sound = new(record, type, loop, spatialize, volume, pitch, ids[0], ids[1], ids[2], wem, globals.NextSourceId());
            sounds.Add(sound);

            return (int)sound.id; // Return play id so script can trigger this sound effect
        }

        public void Write()
        {
            /* Setup some paths */
            string dir = Path.Combine(Const.OUTPUT_PATH, "sd", "enus");
            string bnkPath = Path.Combine(dir, "cs_main.bnk");
            string sourcePath = Path.Combine(Const.ELDEN_PATH, "game", "sd", "enus", "cs_main.bnk");
            string cacheDb = Path.Combine(Const.CACHE_PATH, "bnk", "cs_main.db");
            string buildDb = Path.Combine(dir, "cs_main", "soundbank.db");

            if (Const.DEBUG_REUSE_FILES && File.Exists(bnkPath)) { return; } // if debug_reuse is on, skip if file already created

            /* One-time: convert stock cs_main.bnk -> cached .db (skipped on
             * subsequent builds). The cache lives under CACHE_PATH so it
             * survives build clean operations on OUTPUT_PATH. */
            Directory.CreateDirectory(Path.GetDirectoryName(cacheDb));
            RewwiseDb.ImportBnk(sourcePath, cacheDb, cacheable: true);

            /* Per-build: copy the cached db, patch in our new HIRC objects,
             * export. Doing the patching against a copy avoids corrupting
             * the cache and lets multiple iterative builds reuse the cache. */
            Directory.CreateDirectory(Path.GetDirectoryName(buildDb));
            RewwiseDb.DeleteDb(buildDb);
            File.Copy(cacheDb, buildDb, true);

            /* Load the per-bank templates that drive the subgraph shape we
             * splice. The template provides 6 objects: PlayEvent, PlayAction,
             * StopEvent, StopAction, RandomSequenceContainer, Sound. */
            JsonArray templateJson = JsonNode.Parse(File.ReadAllText(Utility.ResourcePath(@"sound\main_template.json"))).AsArray();
            JsonNode templatePlay = templateJson[0];
            JsonNode templatePlayCall = templateJson[1];
            JsonNode templateStop = templateJson[2];
            JsonNode templateStopCall = templateJson[3];
            JsonNode templateContainer = templateJson[4];
            JsonNode templateData = templateJson[5];

            /* The bank_id used by Action(Play) is the BKHD's bank_id. We need
             * it from the BKHD section's body_json. */
            uint bankId;
            using (var conn = RewwiseDb.Open(buildDb))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT body_json FROM sections WHERE magic = 'BKHD' LIMIT 1";
                string bkhdJson = (string)cmd.ExecuteScalar();
                JsonNode bkhdBody = JsonNode.Parse(bkhdJson);
                bankId = RewwiseDb.ReadUInt(bkhdBody["BKHD"]["bank_id"]);
            }

            /* Open the per-build db, splice in new objects, commit. */
            using (var conn = RewwiseDb.Open(buildDb))
            using (var tx = conn.BeginTransaction())
            {
                /* SELECT the master mixer's body_json (a few KB), parse, mutate
                 * its children list and UPDATE that single row. */
                string mixerJson = RewwiseDb.SelectBodyJson(conn, MASTER_MIXER_HASH);
                if (mixerJson == null) { throw new Exception("Could not find mixer object in cs_main sound bank!"); }
                JsonNode mixerBody = JsonNode.Parse(mixerJson);
                JsonArray mixerChildren = mixerBody["ActorMixer"]["children"]["items"].AsArray();

                var (sectionOrd, nextOrd) = RewwiseDb.HircSectionAndNextOrd(tx);

                /* Per-sound: build the 6-object subgraph, INSERT 6 new rows. */
                List<(JsonNode obj, string hashLabel)> toInsert = new();

                foreach (Sound sound in sounds)
                {
                    /* Copy template json objects */
                    JsonNode soundPlayEvent = templatePlay.DeepClone();
                    JsonNode soundPlayCall = templatePlayCall.DeepClone();
                    JsonNode soundStopEvent = templateStop.DeepClone();
                    JsonNode soundStopCall = templateStopCall.DeepClone();
                    JsonNode container = templateContainer.DeepClone();
                    JsonNode soundData = templateData.DeepClone();

                    /* Generate ids and fill out object fields */
                    container["id"]["Hash"] = globals.NextBnkId();

                    uint sourceId = sound.source;
                    soundData["id"]["Hash"] = globals.NextBnkId();
                    soundData["body"]["Sound"]["bank_source_data"]["media_information"]["source_id"] = sourceId;
                    soundData["body"]["Sound"]["node_base_params"]["direct_parent_id"] = container["id"]["Hash"].GetValue<uint>();

                    container["body"]["RandomSequenceContainer"]["children"]["items"].AsArray()[0] = soundData["id"]["Hash"].GetValue<uint>();
                    container["body"]["RandomSequenceContainer"]["playlist"]["items"].AsArray()[0]["play_id"] = soundData["id"]["Hash"].GetValue<uint>();
                    container["body"]["RandomSequenceContainer"]["node_base_params"]["direct_parent_id"] = MASTER_MIXER_HASH;

                    mixerChildren.Add(container["id"]["Hash"].GetValue<uint>());

                    soundPlayCall["id"]["Hash"] = globals.NextBnkId();
                    soundPlayCall["body"]["Action"]["external_id"] = container["id"]["Hash"].GetValue<uint>();
                    soundPlayCall["body"]["Action"]["params"]["Play"]["bank_id"] = bankId;
                    soundStopCall["id"]["Hash"] = globals.NextBnkId();
                    soundStopCall["body"]["Action"]["external_id"] = container["id"]["Hash"].GetValue<uint>();

                    soundPlayEvent["id"]["String"] = $"Play_{sound.GetPrefix()}{sound.id:D8}0";
                    soundPlayEvent["body"]["Event"]["actions"][0] = soundPlayCall["id"]["Hash"].GetValue<uint>();
                    soundStopEvent["id"]["String"] = $"Stop_{sound.GetPrefix()}{sound.id:D8}0";
                    soundStopEvent["body"]["Event"]["actions"][0] = soundStopCall["id"]["Hash"].GetValue<uint>();

                    /* Insert order matches the JSON-style flow:
                     * sources first, then containers, then events.
                     * ord values are recomputed by prepare_export anyway, so
                     * the relative ordering only affects readability. */
                    toInsert.Add((soundData, null));
                    toInsert.Add((container, null));
                    toInsert.Add((soundPlayCall, null));
                    toInsert.Add((soundStopCall, null));
                    toInsert.Add((soundPlayEvent, null));
                    toInsert.Add((soundStopEvent, null));

                    /* Wem file copies — same as the legacy path. */
                    string wemSrcPath = sound.file;
                    string wemTgtPath = Path.Combine(dir, @$"wem\{sourceId.ToString("D9").Substring(0, 2)}\{sourceId:D9}.wem");
                    Directory.CreateDirectory(Path.GetDirectoryName(wemTgtPath));
                    if (File.Exists(wemTgtPath)) { File.Delete(wemTgtPath); }
                    File.Copy(wemSrcPath, wemTgtPath);
                }

                /* Sort + recount; prepare_export will recompute count anyway,
                 * but writing the right count keeps the schema honest. */
                SillyJsonUtils.SortUInt(mixerChildren);
                mixerBody["ActorMixer"]["children"]["count"] = mixerChildren.Count;
                RewwiseDb.UpdateBodyJson(tx, MASTER_MIXER_HASH, mixerBody.ToJsonString());

                foreach (var (obj, _) in toInsert)
                {
                    var d = RewwiseDb.DescribeTemplateObject(obj);
                    RewwiseDb.InsertHirc(tx, sectionOrd, nextOrd++,
                                         d.idKind, d.idValue, d.idHash, d.label,
                                         d.bodyKind, d.bodyType,
                                         d.directParent, d.overrideBus,
                                         d.bodyJson);
                }

                tx.Commit();
            }

            /* Export the patched .db -> final .bnk via bnk-edit. */
            RewwiseDb.ExportBnk(buildDb, bnkPath);
        }

        [DebuggerDisplay("SND [{record}] [{type}] [{file}]")]
        public record Sound(
            string record,             // id of the source sound. this is the sound record id for "playsound" and the filename for "say" papyrus calls
            Sound.Type type,
            bool loop,                  // play constantly until explicitly stopped
            bool spatialize,            // if true = 3d sound, false = direct speaker play
            float volume,               // these appear to be unused by morrowind but i'm including them
            float pitch,                // these appear to be unused by morrowind but i'm including them
            uint id,                    // id used for script calls to playback this sound
            uint play,
            uint stop,
            string file,                // wem file
            uint source                 // source is wem id
        )
        {
            public enum Type { Voice, SFX }

            public string GetPrefix()
            {
                switch (type)
                {
                    case Type.Voice: return "v";
                    case Type.SFX: return "s";
                    default: throw new Exception("Invalid sound type"); // How did you even get here?
                }
            }

            public bool IsSame(string r, Sound.Type t, bool l, bool s, float v, float p)
            {
                return
                    record.ToLower().Trim() == r.ToLower().Trim() &&
                    type == t &&
                    loop == l &&
                    spatialize == s &&
                    (volume - v) <= 0.01f &&
                    (pitch - p) <= 0.01f;
            }
        }
    }
}
