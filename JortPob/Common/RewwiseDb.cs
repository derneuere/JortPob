using JortPob.Common;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;

namespace JortPob.Common
{
    /// <summary>
    /// Thin helper around the rewwise SQLite soundbank format.
    /// See rewwise-sqllite/storage/src/schema.sql for the on-disk layout.
    ///
    /// The schema (v1) stores one row per HIRC object plus a wems table for
    /// audio payload. body_json stores the externally-tagged HIRCObjectBody
    /// (e.g. {"Sound": {...}}).
    ///
    /// Round-trip: bnk2sqlite.exe imports a .bnk to .db; bnk-edit.exe export
    /// rebuilds the .bnk from a .db (re-deriving sizes/counts via
    /// prepare_export, so the size/count fields you write are best-effort).
    /// </summary>
    public static class RewwiseDb
    {
        // application_id = b"REWU" little-endian. bnk-edit refuses to load a
        // .db with a different value, so any .db we build from scratch must
        // set this PRAGMA.
        public const int APPLICATION_ID = 0x52455755;
        public const int SCHEMA_VERSION = 1;

        // body_type discriminator bytes (Deku tag). Mirror of the schema.
        public static readonly Dictionary<string, int> BodyTypeForKind = new()
        {
            { "State", 1 },
            { "Sound", 2 },
            { "Action", 3 },
            { "Event", 4 },
            { "RandomSequenceContainer", 5 },
            { "SwitchContainer", 6 },
            { "ActorMixer", 7 },
            { "Bus", 8 },
            { "LayerContainer", 9 },
            { "MusicSegment", 10 },
            { "MusicTrack", 11 },
            { "MusicSwitchContainer", 12 },
            { "MusicRandomSequenceContainer", 13 },
            { "Attenuation", 14 },
            { "DialogueEvent", 15 },
            { "EffectShareSet", 16 },
            { "EffectCustom", 17 },
            { "AuxiliaryBus", 18 },
            { "LFOModulator", 19 },
            { "EnvelopeModulator", 20 },
            { "AudioDevice", 21 },
            { "TimeModulator", 22 },
        };

        /* Resolve full paths to the bundled rewwise tools. */
        public static string Bnk2SqliteExe => Utility.ResourcePath(@"tools\Bnk2Json\bnk2sqlite.exe");
        public static string BnkEditExe => Utility.ResourcePath(@"tools\Bnk2Json\bnk-edit.exe");

        /* Open the database for reads + writes, applying tuning pragmas
         * appropriate for build-pipeline use (we trade fsync durability for
         * speed; the .db is always rebuildable from the source .bnk). */
        public static SqliteConnection Open(string dbPath)
        {
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
            }.ToString();
            var conn = new SqliteConnection(connStr);
            conn.Open();
            ApplyTuningPragmas(conn);
            return conn;
        }

        public static void ApplyTuningPragmas(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA synchronous = OFF; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -100000;";
            cmd.ExecuteNonQuery();
        }

        /* Run bnk2sqlite to produce a fresh .db from a .bnk. Returns the
         * .db path. Skips if `dbPath` already exists and `cacheable` is true. */
        public static void ImportBnk(string bnkPath, string dbPath, bool cacheable = true)
        {
            if (cacheable && File.Exists(dbPath))
            {
                return;
            }
            // Wipe stale db and any sidecar WAL/SHM files
            DeleteDb(dbPath);

            string outDir = Path.GetDirectoryName(dbPath);
            Directory.CreateDirectory(outDir);

            // bnk2sqlite writes <stem>.db next to the input .bnk. So we copy
            // the source bnk to a temp location next to where we want the db.
            string tmpBnk = Path.Combine(outDir, Path.GetFileNameWithoutExtension(dbPath) + ".bnk");
            File.Copy(bnkPath, tmpBnk, true);

            ProcessStartInfo psi = new(Bnk2SqliteExe, $"\"{tmpBnk}\"")
            {
                WorkingDirectory = Path.GetDirectoryName(Bnk2SqliteExe),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            Utility.ExecuteProcess(psi, false);

            // Cleanup the temp bnk
            File.Delete(tmpBnk);

            if (!File.Exists(dbPath))
            {
                throw new Exception($"bnk2sqlite did not produce expected db at {dbPath}");
            }
        }

        /* Run bnk-edit export to rebuild a .bnk from the .db. This invokes
         * prepare_export internally so size/count fields don't need to be
         * accurate in the rows we INSERT. */
        public static void ExportBnk(string dbPath, string bnkPath)
        {
            string outDir = Path.GetDirectoryName(bnkPath);
            Directory.CreateDirectory(outDir);

            if (File.Exists(bnkPath)) { File.Delete(bnkPath); }

            ProcessStartInfo psi = new(BnkEditExe, $"export \"{dbPath}\" \"{bnkPath}\"")
            {
                WorkingDirectory = Path.GetDirectoryName(BnkEditExe),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            Utility.ExecuteProcess(psi, false);

            if (!File.Exists(bnkPath))
            {
                throw new Exception($"bnk-edit export did not produce expected bnk at {bnkPath}");
            }
        }

        public static void DeleteDb(string dbPath)
        {
            if (File.Exists(dbPath)) { File.Delete(dbPath); }
            string wal = dbPath + "-wal";
            string shm = dbPath + "-shm";
            if (File.Exists(wal)) { File.Delete(wal); }
            if (File.Exists(shm)) { File.Delete(shm); }
        }

        /* Look up an HIRC object's body_json by its numeric id_hash. */
        public static string SelectBodyJson(SqliteConnection conn, uint idHash)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT body_json FROM hirc_objects WHERE id_hash = $h LIMIT 1";
            cmd.Parameters.AddWithValue("$h", (long)idHash);
            object result = cmd.ExecuteScalar();
            return result == null || result is DBNull ? null : (string)result;
        }

        public static void UpdateBodyJson(SqliteTransaction tx, uint idHash, string bodyJson)
        {
            using var cmd = tx.Connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE hirc_objects SET body_json = $b WHERE id_hash = $h";
            cmd.Parameters.AddWithValue("$b", bodyJson);
            cmd.Parameters.AddWithValue("$h", (long)idHash);
            cmd.ExecuteNonQuery();
        }

        /* Find the HIRC section's ord and the next free ord within it. */
        public static (long sectionOrd, long nextOrd) HircSectionAndNextOrd(SqliteTransaction tx)
        {
            using var cmd = tx.Connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "SELECT section_ord, COALESCE(MAX(ord)+1, 0) " +
                "FROM hirc_objects " +
                "WHERE section_ord = (SELECT ord FROM sections WHERE magic = 'HIRC')";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) { throw new Exception("No HIRC section in db"); }
            // First row may have NULL section_ord if the table is empty; in
            // that case fall back to looking up the section directly.
            if (reader.IsDBNull(0))
            {
                reader.Close();
                using var cmd2 = tx.Connection.CreateCommand();
                cmd2.Transaction = tx;
                cmd2.CommandText = "SELECT ord FROM sections WHERE magic = 'HIRC'";
                long sectOrd = (long)cmd2.ExecuteScalar();
                return (sectOrd, 0);
            }
            return (reader.GetInt64(0), reader.GetInt64(1));
        }

        /* Insert a single HIRC row.
         *
         * - idLabel: the friendly label / id_value when id_kind = String. For
         *   id_kind = Hash, set idLabel to null and pass idHash; we'll write
         *   the decimal hash into id_value for the row to round-trip.
         * - directParent / overrideBus: indexed columns. Pass null if the
         *   body_kind doesn't have routing (e.g. Action, Event).
         */
        public static void InsertHirc(SqliteTransaction tx,
                                      long sectionOrd, long ord,
                                      string idKind, string idValue, uint idHash,
                                      string label,
                                      string bodyKind, int bodyType,
                                      uint? directParent, uint? overrideBus,
                                      string bodyJson)
        {
            using var cmd = tx.Connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO hirc_objects(" +
                "  section_ord, ord, id_kind, id_value, id_hash, label," +
                "  body_kind, body_type, direct_parent, override_bus, body_json)" +
                " VALUES ($so, $o, $ik, $iv, $ih, $lb, $bk, $bt, $dp, $ob, $bj)";
            cmd.Parameters.AddWithValue("$so", sectionOrd);
            cmd.Parameters.AddWithValue("$o", ord);
            cmd.Parameters.AddWithValue("$ik", idKind);
            cmd.Parameters.AddWithValue("$iv", idValue);
            cmd.Parameters.AddWithValue("$ih", (long)idHash);
            cmd.Parameters.AddWithValue("$lb", (object)label ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$bk", bodyKind);
            cmd.Parameters.AddWithValue("$bt", bodyType);
            cmd.Parameters.AddWithValue("$dp", directParent.HasValue ? (object)(long)directParent.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$ob", overrideBus.HasValue ? (object)(long)overrideBus.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$bj", bodyJson);
            cmd.ExecuteNonQuery();
        }

        /* Insert a wem blob (used by from-scratch build; existing flow writes
         * loose .wem files which the game packer picks up separately). */
        public static void InsertWem(SqliteTransaction tx, uint id, byte[] payload)
        {
            using var cmd = tx.Connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO wems(id, payload) VALUES ($i, $p)";
            cmd.Parameters.AddWithValue("$i", (long)id);
            cmd.Parameters.AddWithValue("$p", payload);
            cmd.ExecuteNonQuery();
        }

        /* Helper for the bench-style splice: given a freshly-cloned template
         * HIRC object (a JsonNode like {"id": {"String"|"Hash": ...}, "body":
         * {<kind>: {...}}, ...}), pull out the bits we need to populate the
         * indexed columns + figure out direct_parent / override_bus. */
        public static (string idKind, string idValue, uint idHash, string label,
                       string bodyKind, int bodyType, uint? directParent,
                       uint? overrideBus, string bodyJson)
            DescribeTemplateObject(JsonNode obj)
        {
            string idKind, idValue, label;
            uint idHash;
            JsonNode idNode = obj["id"];
            if (idNode["String"] != null)
            {
                idKind = "String";
                idValue = idNode["String"].GetValue<string>();
                idHash = Utility.FNV1_32_String(idValue);
                label = idValue;
            }
            else
            {
                idKind = "Hash";
                idHash = ReadUInt(idNode["Hash"]);
                idValue = idHash.ToString();
                label = null;
            }

            JsonObject bodyWrapper = obj["body"].AsObject();
            string bodyKind = null;
            JsonNode bodyInner = null;
            foreach (var kv in bodyWrapper)
            {
                bodyKind = kv.Key;
                bodyInner = kv.Value;
                break;
            }
            int bodyType = BodyTypeForKind.TryGetValue(bodyKind, out int t) ? t : 0;

            uint? directParent = null;
            uint? overrideBus = null;

            // Routing extraction mirrors rewwise-storage::extract_routing.
            JsonNode nbp = null;
            switch (bodyKind)
            {
                case "Sound":
                case "RandomSequenceContainer":
                case "SwitchContainer":
                case "ActorMixer":
                case "LayerContainer":
                case "MusicTrack":
                    nbp = bodyInner["node_base_params"];
                    break;
                case "MusicSegment":
                    nbp = bodyInner["music_node_params"]?["node_base_params"];
                    break;
                case "MusicSwitchContainer":
                case "MusicRandomSequenceContainer":
                    nbp = bodyInner["music_trans_node_params"]?["music_node_params"]?["node_base_params"];
                    break;
            }
            if (nbp != null)
            {
                JsonNode dp = nbp["direct_parent_id"];
                JsonNode ob = nbp["override_bus_id"];
                if (dp != null) { directParent = ReadUInt(dp); }
                if (ob != null) { overrideBus = ReadUInt(ob); }
            }
            else if (bodyKind == "Bus" || bodyKind == "AuxiliaryBus")
            {
                JsonNode iv = bodyInner["initial_values"];
                JsonNode ob = iv?["override_bus_id"];
                if (ob != null) { overrideBus = ReadUInt(ob); }
            }

            // body_json is the wrapper { kind: inner }.
            string bodyJson = new JsonObject { [bodyKind] = bodyInner.DeepClone() }.ToJsonString();

            return (idKind, idValue, idHash, label, bodyKind, bodyType,
                    directParent, overrideBus, bodyJson);
        }

        /* JsonNode stores a JSON number using whatever CLR type the writer
         * picked (int, long, uint, etc.). GetValue<uint> only works if the
         * stored type is exactly uint, which it usually isn't for int
         * literals. Read via ToJsonString so we don't care about the
         * underlying CLR slot. */
        private static uint ReadUInt(JsonNode node)
        {
            if (node == null) { return 0; }
            string raw = node.ToJsonString();
            if (uint.TryParse(raw, out uint u)) { return u; }
            // JSON numbers can be negative or larger than uint; coerce via long.
            if (long.TryParse(raw, out long l)) { return (uint)l; }
            // Fallback for trailing whitespace / formatting weirdness.
            return (uint)node.GetValue<long>();
        }
    }
}
