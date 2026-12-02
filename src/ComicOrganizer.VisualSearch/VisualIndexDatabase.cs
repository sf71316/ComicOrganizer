using Microsoft.Data.Sqlite;

namespace ComicOrganizer.VisualSearch;

public sealed record IndexedMangaRecord(
    long Id,
    string Path,
    string Title,
    string Fingerprint,
    int PageCount,
    long UpdatedAt,
    bool HasHeadIndex = false,
    bool HasStyleIndex = false);

public sealed record VisualVectorMeta(
    long VecId,
    int ShardId,
    long MangaId,
    string MangaTitle,
    string MangaPath,
    int PageNo,
    string EntryName,
    bool IsFullPage,
    float X,
    float Y,
    float W,
    float H,
    bool IsDeleted,
    VisualRegionKind RegionKind = VisualRegionKind.FullPage);

public sealed record VisualStyleVectorMeta(
    long VecId,
    int ShardId,
    long MangaId,
    string MangaTitle,
    string MangaPath,
    VisualStyleVariant Variant,
    bool IsDeleted);

public sealed record VisualShardStat(int ShardId, int ActiveCount, int DeletedCount)
{
    public int TotalCount => ActiveCount + DeletedCount;
    public double DeletedRatio => TotalCount > 0 ? (double)DeletedCount / TotalCount : 0;
}

public sealed record VisualIndexOverview(
    int MangaCount,
    int TotalPages,
    int ActiveVectorCount,
    int DeletedVectorCount,
    long LastUpdatedUnixSec,
    IReadOnlyList<VisualShardStat> Shards,
    int HeadIndexedMangaCount = 0,
    int HeadVectorCount = 0,
    int StyleIndexedMangaCount = 0,
    int StyleVectorCount = 0,
    IReadOnlyList<VisualShardStat>? StyleShards = null);

/// <summary>
/// 視覺搜尋專用 SQLite（visual_index.db），與主程式 cache.db 完全隔離。
/// 支援多 shard 記錄、指紋搬移偵測、已刪除作品清理、方案 B 人頭增量補建與 Kaloscope 畫風雙向量索引。
/// </summary>
public sealed class VisualIndexDatabase : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly bool _hasHeadIndexColumn;
    private readonly bool _hasRegionKindColumn;
    private readonly bool _hasStyleIndexColumn;
    private readonly bool _hasStyleVectorsTable;

    public VisualIndexDatabase(string dbPath, bool readOnly = false)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        };
        _conn = new SqliteConnection(builder.ToString());
        _conn.Open();

        if (!readOnly)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS mangas (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    path TEXT NOT NULL UNIQUE,
                    title TEXT NOT NULL,
                    fingerprint TEXT NOT NULL,
                    page_count INTEGER NOT NULL DEFAULT 0,
                    updated_at INTEGER NOT NULL,
                    has_head_index INTEGER NOT NULL DEFAULT 0,
                    has_style_index INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS idx_mangas_fp ON mangas(fingerprint);
                CREATE TABLE IF NOT EXISTS vectors (
                    vec_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    shard_id INTEGER NOT NULL DEFAULT 0,
                    manga_id INTEGER NOT NULL,
                    page_no INTEGER NOT NULL,
                    entry_name TEXT NOT NULL,
                    is_full_page INTEGER NOT NULL,
                    x REAL NOT NULL,
                    y REAL NOT NULL,
                    w REAL NOT NULL,
                    h REAL NOT NULL,
                    is_deleted INTEGER NOT NULL DEFAULT 0,
                    region_kind INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY(manga_id) REFERENCES mangas(id)
                );
                CREATE INDEX IF NOT EXISTS idx_vectors_manga ON vectors(manga_id);
                CREATE INDEX IF NOT EXISTS idx_vectors_shard ON vectors(shard_id, is_deleted);
                CREATE TABLE IF NOT EXISTS style_vectors (
                    vec_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    shard_id INTEGER NOT NULL DEFAULT 0,
                    manga_id INTEGER NOT NULL,
                    variant INTEGER NOT NULL DEFAULT 0,
                    is_deleted INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY(manga_id) REFERENCES mangas(id)
                );
                CREATE INDEX IF NOT EXISTS idx_style_vectors_manga ON style_vectors(manga_id);
                CREATE INDEX IF NOT EXISTS idx_style_vectors_shard ON style_vectors(shard_id, is_deleted);
                """;
            cmd.ExecuteNonQuery();

            EnsureSchemaUpgraded();
            _hasHeadIndexColumn = true;
            _hasRegionKindColumn = true;
            _hasStyleIndexColumn = true;
            _hasStyleVectorsTable = true;
        }
        else
        {
            _hasHeadIndexColumn = HasColumn("mangas", "has_head_index");
            _hasRegionKindColumn = HasColumn("vectors", "region_kind");
            _hasStyleIndexColumn = HasColumn("mangas", "has_style_index");
            _hasStyleVectorsTable = HasTable("style_vectors");
        }
    }

    private bool HasTable(string tableName)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $n;";
        cmd.Parameters.AddWithValue("$n", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private bool HasColumn(string tableName, string columnName)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void EnsureSchemaUpgraded()
    {
        if (!HasColumn("mangas", "has_head_index"))
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE mangas ADD COLUMN has_head_index INTEGER NOT NULL DEFAULT 0;";
            cmd.ExecuteNonQuery();
        }

        if (!HasColumn("mangas", "has_style_index"))
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE mangas ADD COLUMN has_style_index INTEGER NOT NULL DEFAULT 0;";
            cmd.ExecuteNonQuery();
        }

        if (!HasColumn("vectors", "region_kind"))
        {
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                ALTER TABLE vectors ADD COLUMN region_kind INTEGER NOT NULL DEFAULT 0;
                UPDATE vectors SET region_kind = CASE WHEN is_full_page != 0 THEN 0 ELSE 1 END;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    private string MangaSelectColumns =>
        $"id, path, title, fingerprint, page_count, updated_at, {(_hasHeadIndexColumn ? "has_head_index" : "0")}, {(_hasStyleIndexColumn ? "has_style_index" : "0")}";

    private static IndexedMangaRecord ReadMangaRecord(SqliteDataReader r)
        => new(
            r.GetInt64(0),
            r.GetString(1),
            r.GetString(2),
            r.GetString(3),
            r.GetInt32(4),
            r.GetInt64(5),
            r.GetInt32(6) != 0,
            r.GetInt32(7) != 0);

    public IndexedMangaRecord? GetMangaByPath(string path)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT {MangaSelectColumns} FROM mangas WHERE path = $p;";
        cmd.Parameters.AddWithValue("$p", path);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadMangaRecord(r) : null;
    }

    public List<IndexedMangaRecord> FindMangasByFingerprint(string fingerprint)
    {
        var list = new List<IndexedMangaRecord>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT {MangaSelectColumns} FROM mangas WHERE fingerprint = $fp;";
        cmd.Parameters.AddWithValue("$fp", fingerprint);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(ReadMangaRecord(r));
        }
        return list;
    }

    public List<IndexedMangaRecord> ListAllMangas()
    {
        var list = new List<IndexedMangaRecord>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT {MangaSelectColumns} FROM mangas;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(ReadMangaRecord(r));
        }
        return list;
    }

    /// <summary>
    /// 檔案被搬移或改名（指紋相同）時原地更新路徑與標題，完全無須重算向量。
    /// </summary>
    public void UpdateMangaLocation(long mangaId, string newPath, string newTitle)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE mangas SET path = $p, title = $t, updated_at = $ts WHERE id = $id;";
        cmd.Parameters.AddWithValue("$p", newPath);
        cmd.Parameters.AddWithValue("$t", newTitle);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", mangaId);
        cmd.ExecuteNonQuery();
    }

    public long UpsertManga(string path, string title, string fingerprint, int pageCount, bool hasHeadIndex = false, bool hasStyleIndex = false)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO mangas(path, title, fingerprint, page_count, updated_at, has_head_index, has_style_index)
            VALUES ($p, $t, $fp, $pc, $ts, $hh, $hs)
            ON CONFLICT(path) DO UPDATE SET
                title = excluded.title,
                fingerprint = excluded.fingerprint,
                page_count = excluded.page_count,
                updated_at = excluded.updated_at,
                has_head_index = excluded.has_head_index,
                has_style_index = excluded.has_style_index
            RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$p", path);
        cmd.Parameters.AddWithValue("$t", title);
        cmd.Parameters.AddWithValue("$fp", fingerprint);
        cmd.Parameters.AddWithValue("$pc", pageCount);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$hh", hasHeadIndex ? 1 : 0);
        cmd.Parameters.AddWithValue("$hs", hasStyleIndex ? 1 : 0);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>增量補建人頭向量完成後，僅標記該本已具備人頭索引（不動既有指紋與頁數）。</summary>
    public void MarkMangaHeadIndexed(long mangaId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE mangas SET has_head_index = 1, updated_at = $ts WHERE id = $id;";
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", mangaId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>增量補建人物畫風雙向量完成後，僅標記該本已具備畫風索引。</summary>
    public void MarkMangaStyleIndexed(long mangaId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE mangas SET has_style_index = 1, updated_at = $ts WHERE id = $id;";
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", mangaId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>僅標記刪除該本的「人物畫風」向量（用於補建中斷回滾或換版清除，完整保留既有分鏡索引）。</summary>
    public List<(long VecId, int ShardId)> MarkMangaStyleVectorsDeleted(long mangaId, bool removeRows = false)
    {
        var removed = new List<(long, int)>();
        if (!_hasStyleVectorsTable) return removed;

        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT vec_id, shard_id FROM style_vectors WHERE manga_id = $m AND is_deleted = 0;";
            sel.Parameters.AddWithValue("$m", mangaId);
            using var r = sel.ExecuteReader();
            while (r.Read()) removed.Add((r.GetInt64(0), r.GetInt32(1)));
        }

        using var tx = _conn.BeginTransaction();
        if (removed.Count > 0)
        {
            using var upd = _conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE style_vectors SET is_deleted = 1 WHERE manga_id = $m AND is_deleted = 0;";
            upd.Parameters.AddWithValue("$m", mangaId);
            upd.ExecuteNonQuery();
        }
        if (removeRows)
        {
            using var del = _conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM style_vectors WHERE manga_id = $m;";
            del.Parameters.AddWithValue("$m", mangaId);
            del.ExecuteNonQuery();
        }
        tx.Commit();
        return removed;
    }

    /// <summary>僅標記刪除該本的「角色頭像」向量（用於人頭補建中途取消時回滾，保留既有整頁與分鏡索引）。</summary>
    public List<(long VecId, int ShardId)> MarkMangaHeadVectorsDeleted(long mangaId)
    {
        var removed = new List<(long, int)>();
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT vec_id, shard_id FROM vectors WHERE manga_id = $m AND is_deleted = 0 AND region_kind = 2;";
            sel.Parameters.AddWithValue("$m", mangaId);
            using var r = sel.ExecuteReader();
            while (r.Read()) removed.Add((r.GetInt64(0), r.GetInt32(1)));
        }

        if (removed.Count == 0) return removed;

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE vectors SET is_deleted = 1 WHERE manga_id = $m AND is_deleted = 0 AND region_kind = 2;";
        cmd.Parameters.AddWithValue("$m", mangaId);
        cmd.ExecuteNonQuery();
        return removed;
    }

    /// <summary>讀取該本漫畫既有分鏡框（依頁碼分組），供增量補建人頭時做重疊去重，無須重跑分鏡模型。</summary>
    public Dictionary<int, List<VisualPanelBox>> GetPanelBoxesForManga(long mangaId)
    {
        var map = new Dictionary<int, List<VisualPanelBox>>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = _hasRegionKindColumn
            ? "SELECT page_no, x, y, w, h FROM vectors WHERE manga_id = $m AND is_deleted = 0 AND region_kind = 1;"
            : "SELECT page_no, x, y, w, h FROM vectors WHERE manga_id = $m AND is_deleted = 0 AND is_full_page = 0;";
        cmd.Parameters.AddWithValue("$m", mangaId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            int pageNo = r.GetInt32(0);
            if (!map.TryGetValue(pageNo, out var list))
            {
                list = [];
                map[pageNo] = list;
            }
            list.Add(new VisualPanelBox(r.GetFloat(1), r.GetFloat(2), r.GetFloat(3), r.GetFloat(4), 1f, 0));
        }
        return map;
    }

    public List<(long VecId, int ShardId)> MarkMangaVectorsDeleted(long mangaId, bool removeMangaRow = false)
    {
        var removed = new List<(long, int)>();
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT vec_id, shard_id FROM vectors WHERE manga_id = $m AND is_deleted = 0;";
            sel.Parameters.AddWithValue("$m", mangaId);
            using var r = sel.ExecuteReader();
            while (r.Read()) removed.Add((r.GetInt64(0), r.GetInt32(1)));
        }

        using var tx = _conn.BeginTransaction();
        using (var upd = _conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE vectors SET is_deleted = 1 WHERE manga_id = $m AND is_deleted = 0;";
            upd.Parameters.AddWithValue("$m", mangaId);
            upd.ExecuteNonQuery();
        }
        if (removeMangaRow)
        {
            if (_hasStyleVectorsTable)
            {
                using var delStyle = _conn.CreateCommand();
                delStyle.Transaction = tx;
                delStyle.CommandText = "DELETE FROM style_vectors WHERE manga_id = $m;";
                delStyle.Parameters.AddWithValue("$m", mangaId);
                delStyle.ExecuteNonQuery();
            }
            using var del = _conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM vectors WHERE manga_id = $m; DELETE FROM mangas WHERE id = $m;";
            del.Parameters.AddWithValue("$m", mangaId);
            del.ExecuteNonQuery();
        }
        tx.Commit();
        return removed;
    }

    public List<long> InsertStyleVectorsBatch(long mangaId, int shardId, IReadOnlyList<VisualStyleVariant> variants)
    {
        var ids = new List<long>(variants.Count);
        using var tx = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO style_vectors(shard_id, manga_id, variant, is_deleted)
            VALUES ($s, $m, $v, 0)
            RETURNING vec_id;
            """;
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pM = cmd.Parameters.Add("$m", SqliteType.Integer);
        var pV = cmd.Parameters.Add("$v", SqliteType.Integer);
        pS.Value = shardId;
        pM.Value = mangaId;
        foreach (var variant in variants)
        {
            pV.Value = (int)variant;
            ids.Add(Convert.ToInt64(cmd.ExecuteScalar()));
        }
        tx.Commit();
        return ids;
    }

    public Dictionary<long, VisualStyleVectorMeta> GetStyleVectorsByIds(IEnumerable<long> vecIds)
    {
        var result = new Dictionary<long, VisualStyleVectorMeta>();
        if (!_hasStyleVectorsTable) return result;

        var list = vecIds.Distinct().ToList();
        if (list.Count == 0) return result;

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT sv.vec_id, sv.shard_id, sv.manga_id, m.title, m.path, sv.variant, sv.is_deleted
            FROM style_vectors sv
            JOIN mangas m ON m.id = sv.manga_id
            WHERE sv.vec_id IN ({string.Join(',', list)});
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            int varVal = r.GetInt32(5);
            var variant = Enum.IsDefined(typeof(VisualStyleVariant), varVal)
                ? (VisualStyleVariant)varVal
                : VisualStyleVariant.Color;
            var rec = new VisualStyleVectorMeta(
                r.GetInt64(0),
                r.GetInt32(1),
                r.GetInt64(2),
                r.GetString(3),
                r.GetString(4),
                variant,
                r.GetInt32(6) != 0);
            result[rec.VecId] = rec;
        }
        return result;
    }

    public List<long> GetActiveStyleVectorIdsInShard(int shardId)
    {
        var ids = new List<long>();
        if (!_hasStyleVectorsTable) return ids;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT vec_id FROM style_vectors WHERE shard_id = $s AND is_deleted = 0;";
        cmd.Parameters.AddWithValue("$s", shardId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetInt64(0));
        return ids;
    }

    public void PurgeDeletedStyleVectorsInShard(int shardId)
    {
        if (!_hasStyleVectorsTable) return;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM style_vectors WHERE shard_id = $s AND is_deleted = 1;";
        cmd.Parameters.AddWithValue("$s", shardId);
        cmd.ExecuteNonQuery();
    }

    public List<long> InsertVectorsBatch(
        long mangaId,
        int shardId,
        IReadOnlyList<(int PageNo, string EntryName, bool IsFullPage, float X, float Y, float W, float H)> items)
    {
        var converted = new List<(int PageNo, string EntryName, VisualRegionKind RegionKind, float X, float Y, float W, float H)>(items.Count);
        foreach (var it in items)
        {
            converted.Add((it.PageNo, it.EntryName, it.IsFullPage ? VisualRegionKind.FullPage : VisualRegionKind.Panel, it.X, it.Y, it.W, it.H));
        }
        return InsertVectorsBatch(mangaId, shardId, converted);
    }

    public List<long> InsertVectorsBatch(
        long mangaId,
        int shardId,
        IReadOnlyList<(int PageNo, string EntryName, VisualRegionKind RegionKind, float X, float Y, float W, float H)> items)
    {
        var ids = new List<long>(items.Count);
        using var tx = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO vectors(shard_id, manga_id, page_no, entry_name, is_full_page, x, y, w, h, is_deleted, region_kind)
            VALUES ($s, $m, $pn, $en, $fp, $x, $y, $w, $h, 0, $rk)
            RETURNING vec_id;
            """;
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pM = cmd.Parameters.Add("$m", SqliteType.Integer);
        var pPn = cmd.Parameters.Add("$pn", SqliteType.Integer);
        var pEn = cmd.Parameters.Add("$en", SqliteType.Text);
        var pFp = cmd.Parameters.Add("$fp", SqliteType.Integer);
        var pX = cmd.Parameters.Add("$x", SqliteType.Real);
        var pY = cmd.Parameters.Add("$y", SqliteType.Real);
        var pW = cmd.Parameters.Add("$w", SqliteType.Real);
        var pH = cmd.Parameters.Add("$h", SqliteType.Real);
        var pRk = cmd.Parameters.Add("$rk", SqliteType.Integer);

        pS.Value = shardId;
        pM.Value = mangaId;
        foreach (var it in items)
        {
            pPn.Value = it.PageNo;
            pEn.Value = it.EntryName;
            pFp.Value = it.RegionKind == VisualRegionKind.FullPage ? 1 : 0;
            pX.Value = it.X;
            pY.Value = it.Y;
            pW.Value = it.W;
            pH.Value = it.H;
            pRk.Value = (int)it.RegionKind;
            ids.Add(Convert.ToInt64(cmd.ExecuteScalar()));
        }

        tx.Commit();
        return ids;
    }

    public List<long> GetActiveVectorIdsInShard(int shardId)
    {
        var ids = new List<long>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT vec_id FROM vectors WHERE shard_id = $s AND is_deleted = 0;";
        cmd.Parameters.AddWithValue("$s", shardId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetInt64(0));
        return ids;
    }

    public void PurgeDeletedVectorsInShard(int shardId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM vectors WHERE shard_id = $s AND is_deleted = 1;";
        cmd.Parameters.AddWithValue("$s", shardId);
        cmd.ExecuteNonQuery();
    }

    public Dictionary<long, VisualVectorMeta> GetVectorsByIds(IEnumerable<long> vecIds)
    {
        var result = new Dictionary<long, VisualVectorMeta>();
        var list = vecIds.Distinct().ToList();
        if (list.Count == 0) return result;

        using var cmd = _conn.CreateCommand();
        string rkSelect = _hasRegionKindColumn
            ? "v.region_kind"
            : "CASE WHEN v.is_full_page != 0 THEN 0 ELSE 1 END";
        cmd.CommandText = $"""
            SELECT v.vec_id, v.shard_id, v.manga_id, m.title, m.path, v.page_no, v.entry_name, v.is_full_page, v.x, v.y, v.w, v.h, v.is_deleted, {rkSelect}
            FROM vectors v
            JOIN mangas m ON m.id = v.manga_id
            WHERE v.vec_id IN ({string.Join(',', list)});
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            int rkVal = r.GetInt32(13);
            var regionKind = Enum.IsDefined(typeof(VisualRegionKind), rkVal)
                ? (VisualRegionKind)rkVal
                : (r.GetInt32(7) != 0 ? VisualRegionKind.FullPage : VisualRegionKind.Panel);
            var rec = new VisualVectorMeta(
                r.GetInt64(0),
                r.GetInt32(1),
                r.GetInt64(2),
                r.GetString(3),
                r.GetString(4),
                r.GetInt32(5),
                r.GetString(6),
                r.GetInt32(7) != 0,
                r.GetFloat(8),
                r.GetFloat(9),
                r.GetFloat(10),
                r.GetFloat(11),
                r.GetInt32(12) != 0,
                regionKind);
            result[rec.VecId] = rec;
        }
        return result;
    }

    public VisualIndexOverview GetOverview()
    {
        int mangaCount = 0, totalPages = 0, activeVecs = 0, deletedVecs = 0;
        int headIndexedMangas = 0, headVecs = 0;
        int styleIndexedMangas = 0, styleVecs = 0;
        long lastUpdated = 0;
        using (var cmd = _conn.CreateCommand())
        {
            string headMangaExpr = _hasHeadIndexColumn
                ? "(SELECT COUNT(*) FROM mangas WHERE has_head_index != 0)"
                : "0";
            string headVecExpr = _hasRegionKindColumn
                ? "(SELECT COUNT(*) FROM vectors WHERE is_deleted = 0 AND region_kind = 2)"
                : "0";
            string styleMangaExpr = _hasStyleIndexColumn
                ? "(SELECT COUNT(*) FROM mangas WHERE has_style_index != 0)"
                : "0";
            string styleVecExpr = _hasStyleVectorsTable
                ? "(SELECT COUNT(*) FROM style_vectors WHERE is_deleted = 0)"
                : "0";
            cmd.CommandText = $"""
                SELECT
                    (SELECT COUNT(*) FROM mangas),
                    (SELECT COALESCE(SUM(page_count), 0) FROM mangas),
                    (SELECT COUNT(*) FROM vectors WHERE is_deleted = 0),
                    (SELECT COUNT(*) FROM vectors WHERE is_deleted = 1),
                    (SELECT COALESCE(MAX(updated_at), 0) FROM mangas),
                    {headMangaExpr},
                    {headVecExpr},
                    {styleMangaExpr},
                    {styleVecExpr};
                """;
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                mangaCount = r.GetInt32(0);
                totalPages = r.GetInt32(1);
                activeVecs = r.GetInt32(2);
                deletedVecs = r.GetInt32(3);
                lastUpdated = r.GetInt64(4);
                headIndexedMangas = r.GetInt32(5);
                headVecs = r.GetInt32(6);
                styleIndexedMangas = r.GetInt32(7);
                styleVecs = r.GetInt32(8);
            }
        }

        var shards = new List<VisualShardStat>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT shard_id,
                       SUM(CASE WHEN is_deleted = 0 THEN 1 ELSE 0 END),
                       SUM(CASE WHEN is_deleted = 1 THEN 1 ELSE 0 END)
                FROM vectors
                GROUP BY shard_id
                ORDER BY shard_id;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                shards.Add(new VisualShardStat(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2)));
            }
        }

        var styleShards = new List<VisualShardStat>();
        if (_hasStyleVectorsTable)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT shard_id,
                       SUM(CASE WHEN is_deleted = 0 THEN 1 ELSE 0 END),
                       SUM(CASE WHEN is_deleted = 1 THEN 1 ELSE 0 END)
                FROM style_vectors
                GROUP BY shard_id
                ORDER BY shard_id;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                styleShards.Add(new VisualShardStat(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2)));
            }
        }

        return new VisualIndexOverview(
            mangaCount,
            totalPages,
            activeVecs,
            deletedVecs,
            lastUpdated,
            shards,
            headIndexedMangas,
            headVecs,
            styleIndexedMangas,
            styleVecs,
            styleShards);
    }

    public void Dispose() => _conn.Dispose();
}
