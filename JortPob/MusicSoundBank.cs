using FFMpegCore;
using JortPob.Common;
using Microsoft.Data.Sqlite;
using Mutagen.Bethesda.Archives;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using static JortPob.SoundManager;

namespace JortPob
{
    public class MusicSoundBank
    {
        // Stock cs_smain.bnk landmark ids that we splice into.
        private const uint MUSIC_SWITCH_HASH = 618709466;

        private readonly SoundBankGlobals globals;
        public readonly List<Track> tracks;

        public MusicSoundBank(SoundBankGlobals globals)
        {
            this.globals = globals;
            tracks = new();

            if (Const.DEBUG_SKIP_SOUND) { return; }  // yep
        }

        /* Handle Morrowind Music */
        public void ImportMorrowindMusic()
        {
            if(!Const.INCLUDE_MORROWIND_MUSIC) { return; }

            string[] exploreFiles = Directory.GetFiles(Path.Combine(Const.MORROWIND_PATH, "Data Files", "Music", "Explore"));
            string[] battleFiles = Directory.GetFiles(Path.Combine(Const.MORROWIND_PATH, "Data Files", "Music", "Battle"));
            List<string> files = new();
            files.AddRange(exploreFiles);
            files.AddRange(battleFiles);

            foreach (string file in files)
            {
                string ext = Path.GetExtension(file).ToLower();
                string name = Path.GetFileNameWithoutExtension(file).ToLower();
                if (!(ext == ".mp3" || ext == ".wav")) { continue; }  // skip anything thats not a wav or mp3

                Track.Type trackType;
                if (name.Contains("mw battle"))
                {
                    // is battle music
                    trackType = Track.Type.Battle;
                }
                else
                {
                    // Predefined list of day and night tracks. MW does not define times for tracks so I'm just vibing it out
                    switch (name)
                    {
                        case "mx_explore_2":
                        case "mx_explore_4":
                        case "mx_explore_6":
                            trackType = Track.Type.Night; break;
                        case "mx_explore_1":
                        case "mx_explore_3":
                        case "mx_explore_5":
                        case "mx_explore_7":
                        case "morrowind title":
                        default:
                            trackType = Track.Type.Day; break;
                    }
                }
                AddTrack(trackType, file);                    // convert music track and add to list
            }
        }

        /* Handle Skyrim Music */
        public void ImportSkyrimMusic()
        {
            if (!Directory.Exists(Const.SKYRIM_PATH)) { return; }
            if (!Const.INCLUDE_SKYRIM_MUSIC) { return; }

            string bsaPath = Path.Combine(Const.SKYRIM_PATH, "Data", "Skyrim - Sounds.bsa");
            string musicDir = Path.Combine(Const.OUTPUT_PATH, "cache", "music");

            Directory.CreateDirectory(musicDir);

            var archive = Archive.CreateReader(Const.SKYRIM_EDITION_ENUM, bsaPath);
            foreach (var file in archive.Files)
            {
                if (file.Path.StartsWith("music", StringComparison.OrdinalIgnoreCase))
                {
                    string pathInfo = file.Path.ToLower();
                    Track.Type trackType;
                    if (pathInfo.Contains("mus_explore_dlc2solstheim")) { trackType = Track.Type.Day; }
                    else if (pathInfo.Contains("mus_explore_day_0")) { trackType = Track.Type.Day; }
                    else if (pathInfo.Contains("mus_explore_dusk_0")) { trackType = Track.Type.Night; }
                    else if (pathInfo.Contains("mus_explore_night_0")) { trackType = Track.Type.Night; }
                    else if (pathInfo.Contains("mus_explore_morning_0")) { trackType = Track.Type.Day; }
                    else if (pathInfo.Contains("mus_combat_0") && !pathInfo.Contains("_finale") && !pathInfo.Contains("_cg")) { trackType = Track.Type.Battle; }
                    else { continue; } // skip the rest

                    string trackDir = Path.Combine(musicDir, Path.GetFileNameWithoutExtension(file.Path));
                    Directory.CreateDirectory(trackDir);

                    string xwmFile = Path.Combine(trackDir, Path.GetFileName(file.Path));
                    if (!File.Exists(xwmFile))
                    {
                        File.WriteAllBytes(xwmFile, file.GetBytes());
                    }

                    string wavFile = Path.Combine(trackDir, Path.GetFileNameWithoutExtension(file.Path) + ".wav");
                    if (!File.Exists(wavFile))
                    {
                        FFMpegArguments
                            .FromFileInput(xwmFile)
                            .OutputToFile(wavFile, false, options => options
                                .WithFastStart()
                                .WithCustomArgument("-c:a pcm_s32le"))
                            .ProcessSynchronously();
                    }

                    AddTrack(trackType, wavFile);
                }
            }
        }

        private void AddTrack(Track.Type type, string file)
        {
            /* Setup some paths */
            string name = Path.GetFileNameWithoutExtension(file);
            string wav = Path.Combine(Const.CACHE_PATH, "music", name, $"{name}.wav");
            string wem = Path.Combine(Const.CACHE_PATH, "music", name, $"{name}.wem");
            Directory.CreateDirectory(Path.GetDirectoryName(wav));

            /* If wem already created then skip conversion */
            if (!File.Exists(wem))
            {
                /* Some files are mp3 and some are wav. Convert if needed, otherwise just copy paste to cache to get ready for wem conversion */
                if (File.Exists(wav)) { } // file is already in the right location so whatever
                else if (Path.GetExtension(file).ToLower() == ".mp3") { Audio.MP3toWAV(file, wav); }
                else { File.Copy(file, wav); }

                /* Convert wav to wem */
                Audio.WAVtoWEM(wav);
            }

            /* Create play/stop ids and source id for bnk to use */
            uint[] ids = globals.GetEventBnkId("m");

            double duration = Audio.GetDuration(wav);
            Track track = new(type, ids[0], ids[1], ids[2], wem, duration, globals.NextSourceId());
            tracks.Add(track);
        }

        public void Write()
        {
            /* Setup some paths */
            string dir = Path.Combine(Const.OUTPUT_PATH, "sd");
            string bnkPath = Path.Combine(dir, "cs_smain.bnk");
            string sourcePath = Path.Combine(Const.ELDEN_PATH, "game", "sd", "cs_smain.bnk");
            string cacheDb = Path.Combine(Const.CACHE_PATH, "bnk", "cs_smain.db");
            string buildDb = Path.Combine(dir, "cs_smain", "soundbank.db");

            if (Const.DEBUG_REUSE_FILES && File.Exists(bnkPath)) { return; } // if debug_reuse is on, skip if file already created

            /* Convert music files and add the tracks to our track list*/
            ImportMorrowindMusic();
            ImportSkyrimMusic();

            /* One-time: convert stock cs_smain.bnk -> cached .db. */
            Directory.CreateDirectory(Path.GetDirectoryName(cacheDb));
            RewwiseDb.ImportBnk(sourcePath, cacheDb, cacheable: true);

            /* Per-build: copy the cached db, patch in new objects, export. */
            Directory.CreateDirectory(Path.GetDirectoryName(buildDb));
            RewwiseDb.DeleteDb(buildDb);
            File.Copy(cacheDb, buildDb, true);

            /* Load the per-bank templates that drive the new music subgraphs. */
            JsonArray templateJson = JsonNode.Parse(File.ReadAllText(Utility.ResourcePath(@"sound\smain_template.json"))).AsArray();
            JsonNode templateContainer = templateJson[0];
            JsonNode templateSegment = templateJson[1];
            JsonNode templateTrack = templateJson[2];
            JsonNode templateTree = templateJson[3];
            JsonNode templatePlaylist = templateJson[4];

            using (var conn = RewwiseDb.Open(buildDb))
            using (var tx = conn.BeginTransaction())
            {
                /* SELECT the music switch row, parse, mutate, UPDATE.
                 * The stock bnk has a MusicSwitchContainer at hash
                 * MUSIC_SWITCH_HASH that owns the day/night/battle decision
                 * tree. We rewire it to point at three of our own containers. */
                string switchJson = RewwiseDb.SelectBodyJson(conn, MUSIC_SWITCH_HASH);
                if (switchJson == null) { throw new Exception("Could not find music switch in cs_smain sound bank!"); }
                JsonNode switchBody = JsonNode.Parse(switchJson);

                /* Create and id the three top-level containers (day/night/battle). */
                JsonNode dayContainer = templateContainer.DeepClone();
                JsonNode nightContainer = templateContainer.DeepClone();
                JsonNode battleContainer = templateContainer.DeepClone();
                dayContainer["id"]["Hash"] = globals.NextBnkId();
                nightContainer["id"]["Hash"] = globals.NextBnkId();
                battleContainer["id"]["Hash"] = globals.NextBnkId();

                /* Setup switch to use new containers */
                JsonNode switchInner = switchBody["MusicSwitchContainer"];
                JsonArray switchChildren = switchInner["music_trans_node_params"]["music_node_params"]["children"]["items"].AsArray();
                switchChildren.Clear();
                switchChildren.Add(dayContainer["id"]["Hash"].GetValue<uint>());
                switchChildren.Add(nightContainer["id"]["Hash"].GetValue<uint>());
                switchChildren.Add(battleContainer["id"]["Hash"].GetValue<uint>());
                switchInner["music_trans_node_params"]["music_node_params"]["children"]["count"] = switchChildren.Count;
                switchInner["arguments"].AsArray()[0]["group_id"] = 2670057292;  // decision tree args
                switchInner["arguments"].AsArray()[1]["group_id"] = 362379552;
                JsonNode decisionTree = templateTree.DeepClone();
                decisionTree["children"].AsArray()[0]["children"].AsArray()[0]["node_id"] = nightContainer["id"]["Hash"].GetValue<uint>();
                decisionTree["children"].AsArray()[0]["children"].AsArray()[1]["node_id"] = dayContainer["id"]["Hash"].GetValue<uint>();
                decisionTree["children"].AsArray()[1]["children"].AsArray()[0]["node_id"] = battleContainer["id"]["Hash"].GetValue<uint>();
                switchInner["tree"] = decisionTree;
                JsonArray transitionRules = switchInner["music_trans_node_params"]["transition_rules"].AsArray();
                while (transitionRules.Count > 1) { transitionRules.RemoveAt(transitionRules.Count - 1); }
                switchInner["music_trans_node_params"]["transition_rule_count"] = transitionRules.Count;

                /* Create nodes for each custom music track. We track each
                 * generated MusicSegment + MusicTrack and insert them as
                 * separate HIRC rows alongside the three containers. */
                List<JsonNode> musicSegments = new(), musicTracks = new();

                foreach (Track track in tracks)
                {
                    JsonNode container;
                    switch (track.type)
                    {
                        case Track.Type.Night: container = nightContainer; break;
                        case Track.Type.Battle: container = battleContainer; break;
                        case Track.Type.Day: container = dayContainer; break;
                        default: throw new System.Exception("I'm going to rip my dick off.");
                    }

                    JsonNode musicSegment = templateSegment.DeepClone();
                    JsonNode musicTrack = templateTrack.DeepClone();
                    JsonNode playlistEntry = templatePlaylist.DeepClone();

                    musicSegment["id"]["Hash"] = globals.NextBnkId();
                    musicTrack["id"]["Hash"] = globals.NextBnkId();
                    playlistEntry["playlist_item_id"] = globals.NextBnkId();

                    /* Create playlist */
                    playlistEntry["segment_id"] = musicSegment["id"]["Hash"].GetValue<uint>();

                    /* Add segment and playlist to container */
                    container["body"]["MusicRandomSequenceContainer"]["music_trans_node_params"]["music_node_params"]["children"]["items"].AsArray().Add(musicSegment["id"]["Hash"].GetValue<uint>());
                    container["body"]["MusicRandomSequenceContainer"]["playlist_items"].AsArray().Add(playlistEntry);

                    /* Fill out segment */
                    musicSegment["body"]["MusicSegment"]["music_node_params"]["children"]["items"][0] = musicTrack["id"]["Hash"].GetValue<uint>();
                    musicSegment["body"]["MusicSegment"]["markers"].AsArray()[1]["position"] = track.duration; // length of track in millis
                    musicSegment["body"]["MusicSegment"]["music_node_params"]["node_base_params"]["direct_parent_id"] = container["id"]["Hash"].GetValue<uint>();
                    musicSegments.Add(musicSegment);

                    /* Fill out track */
                    musicTrack["body"]["MusicTrack"]["node_base_params"]["direct_parent_id"] = musicSegment["id"]["Hash"].GetValue<uint>();
                    musicTrack["body"]["MusicTrack"]["sources"].AsArray()[0]["media_information"]["source_id"] = track.source;
                    musicTrack["body"]["MusicTrack"]["playlist"].AsArray()[0]["source_id"] = track.source;
                    musicTracks.Add(musicTrack);

                    /* Write wems */
                    string wemSrcPath = track.file;
                    string wemTgtPath = Path.Combine(dir, @$"wem\{track.source.ToString("D9").Substring(0, 2)}\{track.source:D9}.wem");
                    Directory.CreateDirectory(Path.GetDirectoryName(wemTgtPath));
                    if (File.Exists(wemTgtPath)) { File.Delete(wemTgtPath); }
                    File.Copy(wemSrcPath, wemTgtPath);
                }

                /* Sort children of the three top-level containers ascending. */
                SillyJsonUtils.SortUInt(dayContainer["body"]["MusicRandomSequenceContainer"]["music_trans_node_params"]["music_node_params"]["children"]["items"]);
                SillyJsonUtils.SortUInt(nightContainer["body"]["MusicRandomSequenceContainer"]["music_trans_node_params"]["music_node_params"]["children"]["items"]);
                SillyJsonUtils.SortUInt(battleContainer["body"]["MusicRandomSequenceContainer"]["music_trans_node_params"]["music_node_params"]["children"]["items"]);

                /* Modify playlist settings */
                void SetupPlaylist(JsonNode container)
                {
                    container["body"]["MusicRandomSequenceContainer"]["playlist_item_count"] = container["body"]["MusicRandomSequenceContainer"]["playlist_items"].AsArray().Count;
                    JsonNode playlistSettings = container["body"]["MusicRandomSequenceContainer"]["playlist_items"].AsArray()[0];
                    playlistSettings["child_count"] = container["body"]["MusicRandomSequenceContainer"]["playlist_items"].AsArray().Count - 1; // yep
                }
                SetupPlaylist(dayContainer);
                SetupPlaylist(nightContainer);
                SetupPlaylist(battleContainer);

                /* Persist switch + insert new rows. */
                RewwiseDb.UpdateBodyJson(tx, MUSIC_SWITCH_HASH, switchBody.ToJsonString());

                var (sectionOrd, nextOrd) = RewwiseDb.HircSectionAndNextOrd(tx);

                /* Inserts: tracks, then segments, then top-level containers
                 * (matches the original visual ordering — JSON-style flow
                 * also did `Insert(0, …)` for these two groups). */
                foreach (JsonNode trk in musicTracks)
                {
                    var d = RewwiseDb.DescribeTemplateObject(trk);
                    RewwiseDb.InsertHirc(tx, sectionOrd, nextOrd++, d.idKind, d.idValue, d.idHash, d.label,
                                         d.bodyKind, d.bodyType, d.directParent, d.overrideBus, d.bodyJson);
                }
                foreach (JsonNode seg in musicSegments)
                {
                    var d = RewwiseDb.DescribeTemplateObject(seg);
                    RewwiseDb.InsertHirc(tx, sectionOrd, nextOrd++, d.idKind, d.idValue, d.idHash, d.label,
                                         d.bodyKind, d.bodyType, d.directParent, d.overrideBus, d.bodyJson);
                }
                foreach (JsonNode cnt in new[] { dayContainer, nightContainer, battleContainer })
                {
                    var d = RewwiseDb.DescribeTemplateObject(cnt);
                    RewwiseDb.InsertHirc(tx, sectionOrd, nextOrd++, d.idKind, d.idValue, d.idHash, d.label,
                                         d.bodyKind, d.bodyType, d.directParent, d.overrideBus, d.bodyJson);
                }

                tx.Commit();
            }

            /* Export the patched .db -> final .bnk via bnk-edit. */
            RewwiseDb.ExportBnk(buildDb, bnkPath);
        }

        [DebuggerDisplay("MUSIC [{record}] [{type}] [{file}]")]
        public record Track(
            Track.Type type,
            uint id,                    // id used for script calls to playback this sound @TODO: DEPRECATED AND UNUSED
            uint play,
            uint stop,
            string file,                // wem file
            double duration,            // millis
            uint source                 // source is wem id
        )
        {
            public enum Type { Day, Night, Battle }
        }
    }
}
