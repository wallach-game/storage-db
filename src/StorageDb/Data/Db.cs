using Microsoft.Data.Sqlite;

namespace StorageDb.Data;

public record Item(long Id, long? ParentId, string Name, string Description,
    string CreatedAt, string UpdatedAt, string? PrintedAt, int ChildCount, long? PhotoId,
    double? Quantity, double? MaxQuantity, string[] Materials, string[] Codes, string[] Tags,
    long? TypeId, int TypeCount, double? Occupancy, double? Size, bool SizeManual, string? MissingAt, long? SeenIn, string? SeenInName, double? RelSize, double? RelLearned, double? Capacity, int Observations, double? UnitPrice);

public record LabelCount(string Name, int Count);

/// <summary>Free-text lists on an item that work the same way: several per item, case-insensitive.</summary>
public enum LabelKind { Material, Tag }

public record PathEntry(long Id, string Name);

public class Db(string path)
{
    private readonly string _cs = new SqliteConnectionStringBuilder { DataSource = path }.ToString();

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        Exec(c, "PRAGMA foreign_keys = ON;");
        return c;
    }

    public void Migrate()
    {
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS items (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                parent_id   INTEGER REFERENCES items(id),
                name        TEXT NOT NULL,
                description TEXT NOT NULL DEFAULT '',
                created_at  TEXT NOT NULL,
                updated_at  TEXT NOT NULL,
                printed_at  TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_items_parent ON items(parent_id);
            CREATE TABLE IF NOT EXISTS photos (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                item_id    INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
                mime       TEXT NOT NULL,
                data       BLOB NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_photos_item ON photos(item_id);
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS item_materials (
                item_id  INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
                material TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY (item_id, material)
            );
            CREATE INDEX IF NOT EXISTS ix_item_materials_material ON item_materials(material);
            CREATE TABLE IF NOT EXISTS item_tags (
                item_id INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
                tag     TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY (item_id, tag)
            );
            CREATE INDEX IF NOT EXISTS ix_item_tags_tag ON item_tags(tag);
            CREATE TABLE IF NOT EXISTS item_codes (
                item_id INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
                code    TEXT NOT NULL,
                PRIMARY KEY (item_id, code)
            );
            CREATE INDEX IF NOT EXISTS ix_item_codes_code ON item_codes(code);
            """);

        // columns added later: add to existing databases
        var columns = new HashSet<string>();
        using (var cmd = Cmd(c, "SELECT name FROM pragma_table_info('items')"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) columns.Add(r.GetString(0));
        if (!columns.Contains("quantity")) Exec(c, "ALTER TABLE items ADD COLUMN quantity REAL");
        if (!columns.Contains("max_quantity")) Exec(c, "ALTER TABLE items ADD COLUMN max_quantity REAL");
        // items of the same type (duplicates) share type_id = id of the first one
        if (!columns.Contains("type_id")) Exec(c, "ALTER TABLE items ADD COLUMN type_id INTEGER");
        Exec(c, "CREATE INDEX IF NOT EXISTS ix_items_type ON items(type_id)");
        // how full a box is in % (over 100 = overfilled), and an item's size in % of a box:
        // typed in (size_manual = 1) or estimated from occupancy changes instead of measuring
        if (!columns.Contains("occupancy")) Exec(c, "ALTER TABLE items ADD COLUMN occupancy REAL");
        if (!columns.Contains("size")) Exec(c, "ALTER TABLE items ADD COLUMN size REAL");
        // set when an item could not be found (e.g. during inventura); cleared when it turns up
        if (!columns.Contains("missing_at")) Exec(c, "ALTER TABLE items ADD COLUMN missing_at TEXT");
        // misplaced: scanned in another box than recorded (during inventura)
        if (!columns.Contains("seen_in")) Exec(c, "ALTER TABLE items ADD COLUMN seen_in INTEGER");
        // relative size without a unit (1 = normal, 2 = twice as big): weights the share of a box's occupancy
        if (!columns.Contains("rel_size")) Exec(c, "ALTER TABLE items ADD COLUMN rel_size REAL");
        // learned over time from occupancy snapshots: an item's relative size, a box's capacity in the same units
        if (!columns.Contains("rel_learned")) Exec(c, "ALTER TABLE items ADD COLUMN rel_learned REAL");
        if (!columns.Contains("capacity")) Exec(c, "ALTER TABLE items ADD COLUMN capacity REAL");
        Exec(c, """
            CREATE TABLE IF NOT EXISTS occupancy_obs (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                box_id     INTEGER NOT NULL,
                occupancy  REAL NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_occupancy_obs_box ON occupancy_obs(box_id);
            CREATE TABLE IF NOT EXISTS occupancy_obs_items (
                obs_id  INTEGER NOT NULL REFERENCES occupancy_obs(id) ON DELETE CASCADE,
                item_id INTEGER NOT NULL,
                PRIMARY KEY (obs_id, item_id)
            );
            CREATE INDEX IF NOT EXISTS ix_occupancy_obs_items_item ON occupancy_obs_items(item_id);
            """);
        if (!columns.Contains("size_manual")) Exec(c, "ALTER TABLE items ADD COLUMN size_manual INTEGER NOT NULL DEFAULT 0");
        // purchase price of one piece (CZK), for pricing parts used in client projects
        if (!columns.Contains("unit_price")) Exec(c, "ALTER TABLE items ADD COLUMN unit_price REAL");
    }

    private const string ItemSelect = """
        SELECT i.id, i.parent_id, i.name, i.description, i.created_at, i.updated_at, i.printed_at,
               (SELECT COUNT(*) FROM items c WHERE c.parent_id = i.id),
               (SELECT MIN(p.id) FROM photos p WHERE p.item_id = i.id),
               i.quantity, i.max_quantity,
               (SELECT group_concat(m.material, char(31)) FROM item_materials m WHERE m.item_id = i.id),
               (SELECT group_concat(k.code, char(31)) FROM item_codes k WHERE k.item_id = i.id),
               (SELECT group_concat(t.tag, char(31)) FROM item_tags t WHERE t.item_id = i.id),
               i.type_id,
               CASE WHEN i.type_id IS NULL THEN 1 ELSE (SELECT COUNT(*) FROM items s WHERE s.type_id = i.type_id) END,
               i.occupancy, i.size, i.size_manual, i.missing_at,
               i.seen_in, (SELECT x.name FROM items x WHERE x.id = i.seen_in), i.rel_size,
               i.rel_learned, i.capacity, (SELECT COUNT(*) FROM occupancy_obs_items oi WHERE oi.item_id = i.id),
               i.unit_price
        FROM items i
        """;

    private static Item ReadItem(SqliteDataReader r) => new(
        r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.GetString(2), r.GetString(3),
        r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6),
        r.GetInt32(7), r.IsDBNull(8) ? null : r.GetInt64(8),
        r.IsDBNull(9) ? null : r.GetDouble(9), r.IsDBNull(10) ? null : r.GetDouble(10),
        r.IsDBNull(11) ? [] : r.GetString(11).Split('\u001f').Order(StringComparer.OrdinalIgnoreCase).ToArray(),
        r.IsDBNull(12) ? [] : r.GetString(12).Split('\u001f').Order(StringComparer.Ordinal).ToArray(),
        r.IsDBNull(13) ? [] : r.GetString(13).Split('\u001f').Order(StringComparer.OrdinalIgnoreCase).ToArray(),
        r.IsDBNull(14) ? null : r.GetInt64(14), r.GetInt32(15),
        r.IsDBNull(16) ? null : r.GetDouble(16), r.IsDBNull(17) ? null : r.GetDouble(17), r.GetInt64(18) != 0,
        r.IsDBNull(19) ? null : r.GetString(19),
        r.IsDBNull(20) ? null : r.GetInt64(20), r.IsDBNull(21) ? null : r.GetString(21),
        r.IsDBNull(22) ? null : r.GetDouble(22),
        r.IsDBNull(23) ? null : r.GetDouble(23), r.IsDBNull(24) ? null : r.GetDouble(24), r.GetInt32(25),
        r.IsDBNull(26) ? null : r.GetDouble(26));

    private static List<Item> QueryItems(SqliteConnection c, string where, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, $"{ItemSelect} {where}", args);
        using var r = cmd.ExecuteReader();
        var list = new List<Item>();
        while (r.Read()) list.Add(ReadItem(r));
        return list;
    }

    public Item? Get(long id)
    {
        using var c = Open();
        return QueryItems(c, "WHERE i.id = $id", ("$id", id)).FirstOrDefault();
    }

    public List<Item> Children(long? parentId)
    {
        using var c = Open();
        return parentId is null
            ? QueryItems(c, "WHERE i.parent_id IS NULL ORDER BY i.name COLLATE NOCASE")
            : QueryItems(c, "WHERE i.parent_id = $p ORDER BY i.name COLLATE NOCASE", ("$p", parentId));
    }

    public List<Item> Search(string q)
    {
        using var c = Open();
        return QueryItems(c, """
            WHERE i.name LIKE $q OR i.description LIKE $q
               OR EXISTS (SELECT 1 FROM item_materials m WHERE m.item_id = i.id AND m.material LIKE $q)
               OR EXISTS (SELECT 1 FROM item_tags t WHERE t.item_id = i.id AND t.tag LIKE $q)
               OR EXISTS (SELECT 1 FROM item_codes k WHERE k.item_id = i.id AND k.code LIKE $q)
            ORDER BY i.name COLLATE NOCASE LIMIT 200
            """, ("$q", $"%{q}%"));
    }

    private static (string Table, string Column) Label(LabelKind kind) => kind switch
    {
        LabelKind.Material => ("item_materials", "material"),
        LabelKind.Tag => ("item_tags", "tag"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public List<Item> ByLabel(LabelKind kind, string value)
    {
        var (table, col) = Label(kind);
        using var c = Open();
        return QueryItems(c, $"""
            WHERE EXISTS (SELECT 1 FROM {table} l WHERE l.item_id = i.id AND l.{col} = $v)
            ORDER BY i.name COLLATE NOCASE
            """, ("$v", value));
    }

    /// <summary>
    /// Existing items whose name resembles <paramref name="name"/> (word-based, ignoring case and
    /// diacritics, word beginnings count) — shown while creating an item to avoid duplicates.
    /// </summary>
    public List<Item> Similar(string name, long? exclude, int max = 6)
    {
        var query = Words(name);
        if (query.Count == 0) return [];
        var whole = Normalize(name);

        var candidates = new List<(long Id, string Name)>();
        using (var c = Open())
        using (var cmd = Cmd(c, "SELECT id, name FROM items"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) candidates.Add((r.GetInt64(0), r.GetString(1)));

        var ranked = candidates
            .Where(x => x.Id != exclude)
            .Select(x =>
            {
                var words = Words(x.Name);
                int matched = query.Count(q => words.Any(w => WordMatch(q, w)));
                double score = (double)matched / query.Count + (Normalize(x.Name).Contains(whole) ? 1 : 0);
                return (x.Id, x.Name, Score: score, Matched: matched);
            })
            .Where(x => x.Matched > 0 && x.Score >= 0.5)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Name.Length)
            .Take(max)
            .Select(x => x.Id)
            .ToList();
        return ranked.Select(Get).OfType<Item>().ToList();
    }

    // typed word q vs stored word w: prefix, inside (longer words), or same stem —
    // Czech endings differ ("šroubky" / "šroubek" share "sroub")
    private static bool WordMatch(string q, string w)
    {
        if (w.StartsWith(q) || (q.Length >= 4 && w.Contains(q))) return true;
        int common = 0;
        while (common < q.Length && common < w.Length && q[common] == w[common]) common++;
        return common >= 4 && common >= 0.7 * Math.Min(q.Length, w.Length);
    }

    private static string Normalize(string s)
    {
        var d = s.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(d.Length);
        foreach (var ch in d)
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    private static List<string> Words(string s) =>
        System.Text.RegularExpressions.Regex.Split(Normalize(s), @"[^\p{L}\p{N}]+").Where(w => w.Length >= 2).Distinct().ToList();

    public List<Item> Unprinted()
    {
        using var c = Open();
        // items with their own EAN / barcode don't need our sticker
        return QueryItems(c, """
            WHERE i.printed_at IS NULL AND NOT EXISTS (SELECT 1 FROM item_codes k WHERE k.item_id = i.id)
            ORDER BY i.id
            """);
    }

    /// <summary>Ancestors of an item, root first (item itself excluded).</summary>
    public List<PathEntry> Path(long id)
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            WITH RECURSIVE up(id, parent_id, name, depth) AS (
                SELECT id, parent_id, name, 0 FROM items WHERE id = (SELECT parent_id FROM items WHERE id = $id)
                UNION ALL
                SELECT i.id, i.parent_id, i.name, up.depth + 1 FROM items i JOIN up ON i.id = up.parent_id
                WHERE up.depth < 100
            )
            SELECT id, name FROM up ORDER BY depth DESC
            """, ("$id", id));
        using var r = cmd.ExecuteReader();
        var list = new List<PathEntry>();
        while (r.Read()) list.Add(new(r.GetInt64(0), r.GetString(1)));
        return list;
    }

    /// <summary>Locations that most recently got something put in (by last change of their contents).</summary>
    public List<Item> RecentParents(int n)
    {
        using var c = Open();
        return QueryItems(c, """
            JOIN (SELECT parent_id AS pid, MAX(updated_at) AS last FROM items WHERE parent_id IS NOT NULL GROUP BY parent_id) r
              ON r.pid = i.id
            ORDER BY r.last DESC LIMIT $n
            """, ("$n", n));
    }

    /// <summary>Locations holding the most items.</summary>
    public List<Item> FrequentParents(int n)
    {
        using var c = Open();
        return QueryItems(c, """
            JOIN (SELECT parent_id AS pid, COUNT(*) AS cnt FROM items WHERE parent_id IS NOT NULL GROUP BY parent_id) r
              ON r.pid = i.id
            ORDER BY r.cnt DESC, i.name COLLATE NOCASE LIMIT $n
            """, ("$n", n));
    }

    /// <summary>Items carrying one of the given alternate codes (EAN etc.).</summary>
    public List<Item> ByCode(IEnumerable<string> codes)
    {
        using var c = Open();
        var list = codes.Distinct().ToList();
        var names = list.Select((_, i) => $"$c{i}").ToList();
        return QueryItems(c, $"""
            WHERE EXISTS (SELECT 1 FROM item_codes k WHERE k.item_id = i.id AND k.code IN ({string.Join(",", names)}))
            ORDER BY i.id
            """, names.Zip(list, (n, v) => (n, (object?)v)).ToArray());
    }

    private static void SetCodes(SqliteConnection c, long id, IEnumerable<string> codes)
    {
        Cmd(c, "DELETE FROM item_codes WHERE item_id = $id", ("$id", id)).ExecuteNonQuery();
        foreach (var code in codes.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct())
            Cmd(c, "INSERT OR IGNORE INTO item_codes (item_id, code) VALUES ($id, $c)", ("$id", id), ("$c", code)).ExecuteNonQuery();
    }

    public List<LabelCount> Labels(LabelKind kind)
    {
        var (table, col) = Label(kind);
        using var c = Open();
        using var cmd = Cmd(c, $"SELECT MIN({col}), COUNT(*) FROM {table} GROUP BY {col} ORDER BY {col}");
        using var r = cmd.ExecuteReader();
        var list = new List<LabelCount>();
        while (r.Read()) list.Add(new(r.GetString(0), r.GetInt32(1)));
        return list;
    }

    /// <summary>Replaces an item's materials / tags; reuses the existing spelling ("Gasoline" = "gasoline").</summary>
    private static void SetLabels(SqliteConnection c, LabelKind kind, long id, IEnumerable<string> values)
    {
        var (table, col) = Label(kind);
        Cmd(c, $"DELETE FROM {table} WHERE item_id = $id", ("$id", id)).ExecuteNonQuery();
        var clean = values
            .Select(v => string.Join(' ', v.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Where(v => v.Length > 0)
            .DistinctBy(v => v.ToLowerInvariant());
        foreach (var v in clean)
        {
            var existing = Cmd(c, $"SELECT {col} FROM {table} WHERE {col} = $v LIMIT 1", ("$v", v)).ExecuteScalar() as string;
            Cmd(c, $"INSERT OR IGNORE INTO {table} (item_id, {col}) VALUES ($id, $v)", ("$id", id), ("$v", existing ?? v)).ExecuteNonQuery();
        }
    }

    public long Create(string name, string description, long? parentId, double? quantity, double? maxQuantity,
        double? occupancy, double? size, double? relSize, IEnumerable<string> materials, IEnumerable<string> codes, IEnumerable<string> tags,
        double? unitPrice = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Now();
        using var cmd = Cmd(c, """
            INSERT INTO items (parent_id, name, description, quantity, max_quantity, occupancy, size, size_manual, rel_size, unit_price, created_at, updated_at)
            VALUES ($p, $n, $d, $q, $mq, $o, $sz, $sz IS NOT NULL, $rs, $up, $now, $now) RETURNING id
            """, ("$p", parentId), ("$n", name), ("$d", description), ("$q", quantity), ("$mq", maxQuantity),
            ("$o", occupancy), ("$sz", size), ("$rs", relSize), ("$up", unitPrice), ("$now", now));
        var id = (long)cmd.ExecuteScalar()!;
        // a new item with a known size makes its box fuller
        if (parentId is long np) PutIn(c, id, np);
        SetLabels(c, LabelKind.Material, id, materials);
        SetLabels(c, LabelKind.Tag, id, tags);
        SetCodes(c, id, codes);
        tx.Commit();
        return id;
    }

    public void Update(long id, string name, string description, long? parentId, double? quantity, double? maxQuantity,
        double? occupancy, double? size, double? relSize, IEnumerable<string> materials, IEnumerable<string> codes, IEnumerable<string> tags,
        double? unitPrice = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        // a typed size counts from now on (also for the box the item is moved into); clearing it makes it estimated again
        var oldSize = Cmd(c, "SELECT CASE WHEN size_manual THEN size END FROM items WHERE id = $id", ("$id", id)).ExecuteScalar() as double?;
        if (size != oldSize)
            Cmd(c, "UPDATE items SET size = $s, size_manual = $s IS NOT NULL WHERE id = $id", ("$s", size), ("$id", id)).ExecuteNonQuery();
        Move(c, id, parentId);
        var oldOccupancy = Cmd(c, "SELECT occupancy FROM items WHERE id = $id", ("$id", id)).ExecuteScalar() as double?;
        Cmd(c, """
            UPDATE items SET name = $n, description = $d, quantity = $q, max_quantity = $mq, rel_size = $rs, unit_price = $up, updated_at = $now
            WHERE id = $id
            """,
            ("$n", name), ("$d", description), ("$q", quantity), ("$mq", maxQuantity), ("$rs", relSize), ("$up", unitPrice),
            ("$now", Now()), ("$id", id)).ExecuteNonQuery();
        if (occupancy != oldOccupancy) SetOccupancy(c, id, occupancy);
        SetLabels(c, LabelKind.Material, id, materials);
        SetLabels(c, LabelKind.Tag, id, tags);
        SetCodes(c, id, codes);
        tx.Commit();
    }

    public List<Item> ByType(long typeId)
    {
        using var c = Open();
        return QueryItems(c, "WHERE i.type_id = $t ORDER BY i.id", ("$t", typeId));
    }

    /// <summary>Renames one item, or every item of its type when <paramref name="all"/>; returns the renamed IDs.</summary>
    public List<long> Rename(long id, string name, bool all)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var typeId = Cmd(c, "SELECT type_id FROM items WHERE id = $id", ("$id", id)).ExecuteScalar() as long?;
        var ids = new List<long>();
        using (var cmd = all && typeId is not null
            ? Cmd(c, "UPDATE items SET name = $n, updated_at = $now WHERE type_id = $t RETURNING id", ("$n", name), ("$now", Now()), ("$t", typeId))
            : Cmd(c, "UPDATE items SET name = $n, updated_at = $now WHERE id = $id RETURNING id", ("$n", name), ("$now", Now()), ("$id", id)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) ids.Add(r.GetInt64(0));
        tx.Commit();
        return ids;
    }

    /// <summary>Takes an item out of its type; a type left with one item is dissolved.</summary>
    public void Unlink(long id)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var typeId = Cmd(c, "SELECT type_id FROM items WHERE id = $id", ("$id", id)).ExecuteScalar() as long?;
        if (typeId is null) return;
        Cmd(c, "UPDATE items SET type_id = NULL WHERE id = $id", ("$id", id)).ExecuteNonQuery();
        Cmd(c, "UPDATE items SET type_id = NULL WHERE type_id = $t AND (SELECT COUNT(*) FROM items WHERE type_id = $t) < 2",
            ("$t", typeId)).ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>Moves everything directly inside <paramref name="sourceId"/> into <paramref name="targetId"/>.</summary>
    public int EmptyInto(long sourceId, long targetId)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var ids = new List<long>();
        using (var cmd = Cmd(c, "SELECT id FROM items WHERE parent_id = $s", ("$s", sourceId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) ids.Add(r.GetInt64(0));
        foreach (var child in ids) Move(c, child, targetId);
        tx.Commit();
        return ids.Count;
    }

    /// <summary>Copies an item (fields, materials, tags, codes, photos; not its contents) under a new ID.</summary>
    public long Duplicate(long id)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Now();
        // the copy and the original become the same item type
        Cmd(c, "UPDATE items SET type_id = COALESCE(type_id, id) WHERE id = $id", ("$id", id)).ExecuteNonQuery();
        var newId = (long)Cmd(c, """
            INSERT INTO items (parent_id, name, description, quantity, max_quantity, type_id, size, size_manual, rel_size, unit_price, created_at, updated_at)
            SELECT parent_id, name, description, quantity, max_quantity, type_id, size, size_manual, rel_size, unit_price, $now, $now FROM items WHERE id = $id
            RETURNING id
            """, ("$id", id), ("$now", now)).ExecuteScalar()!;
        // the copy sits in the same box, so the box gets fuller by its size
        if (Cmd(c, "SELECT parent_id FROM items WHERE id = $id", ("$id", newId)).ExecuteScalar() is long dupParent)
            PutIn(c, newId, dupParent);
        Cmd(c, "INSERT INTO item_tags (item_id, tag) SELECT $new, tag FROM item_tags WHERE item_id = $id",
            ("$new", newId), ("$id", id)).ExecuteNonQuery();
        Cmd(c, "INSERT INTO item_materials (item_id, material) SELECT $new, material FROM item_materials WHERE item_id = $id",
            ("$new", newId), ("$id", id)).ExecuteNonQuery();
        Cmd(c, "INSERT INTO item_codes (item_id, code) SELECT $new, code FROM item_codes WHERE item_id = $id",
            ("$new", newId), ("$id", id)).ExecuteNonQuery();
        Cmd(c, "INSERT INTO photos (item_id, mime, data, created_at) SELECT $new, mime, data, $now FROM photos WHERE item_id = $id ORDER BY id",
            ("$new", newId), ("$id", id), ("$now", now)).ExecuteNonQuery();
        tx.Commit();
        return newId;
    }

    /// <summary>Adds <paramref name="delta"/> to the amount atomically (never below 0).</summary>
    public void AdjustQuantity(long id, double delta)
    {
        using var c = Open();
        Cmd(c, "UPDATE items SET quantity = MAX(0, COALESCE(quantity, 0) + $d), updated_at = $now WHERE id = $id",
            ("$d", delta), ("$now", Now()), ("$id", id)).ExecuteNonQuery();
    }

    public void SetParent(long id, long? parentId)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Move(c, id, parentId);
        tx.Commit();
    }

    /// <summary>Sets how full a box is and re-estimates the sizes of the items inside.</summary>
    public void SetOccupancy(long id, double? occupancy)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        SetOccupancy(c, id, occupancy);
        tx.Commit();
    }

    private static void SetOccupancy(SqliteConnection c, long id, double? occupancy)
    {
        Cmd(c, "UPDATE items SET occupancy = $o, updated_at = $now WHERE id = $id",
            ("$o", occupancy), ("$now", Now()), ("$id", id)).ExecuteNonQuery();
        if (occupancy is not double o) return;
        // snapshot of what is inside at this occupancy; all snapshots together "measure" items and boxes
        if (Cmd(c, "SELECT COUNT(*) FROM items WHERE parent_id = $id", ("$id", id)).ExecuteScalar() is long n && n > 0)
        {
            var obs = (long)Cmd(c, "INSERT INTO occupancy_obs (box_id, occupancy, created_at) VALUES ($id, $o, $now) RETURNING id",
                ("$id", id), ("$o", o), ("$now", Now())).ExecuteScalar()!;
            Cmd(c, "INSERT INTO occupancy_obs_items (obs_id, item_id) SELECT $obs, id FROM items WHERE parent_id = $id",
                ("$obs", obs), ("$id", id)).ExecuteNonQuery();
            Learn(c);
        }
        // typed sizes are kept; the rest of the space is shared by the other items, weighted by relative size (default 1)
        Cmd(c, """
            UPDATE items SET size = ROUND(MAX(0, $o - (SELECT COALESCE(SUM(x.size), 0) FROM items x WHERE x.parent_id = $id AND x.size_manual))
                                    * COALESCE(rel_size, 1)
                                    / (SELECT SUM(COALESCE(x.rel_size, 1)) FROM items x WHERE x.parent_id = $id AND NOT x.size_manual), 2)
            WHERE parent_id = $id AND NOT size_manual
            """, ("$o", o), ("$id", id)).ExecuteNonQuery();
    }

    /// <summary>Moves an item and keeps the occupancy of both boxes up to date.</summary>
    private static void Move(SqliteConnection c, long id, long? parentId)
    {
        var old = Cmd(c, "SELECT parent_id FROM items WHERE id = $id", ("$id", id)).ExecuteScalar() as long?;
        if (old == parentId) return;
        TakeOut(c, id);
        Cmd(c, "UPDATE items SET parent_id = $p, missing_at = NULL, seen_in = NULL, updated_at = $now WHERE id = $id",
            ("$p", parentId), ("$now", Now()), ("$id", id)).ExecuteNonQuery();
        if (parentId is long p) PutIn(c, id, p);
    }

    /// <summary>
    /// Before an item leaves its box: the box loses the item's size. An item without a known size takes
    /// its share of the space not taken by sized items, weighted by relative size; that becomes its estimated size.
    /// </summary>
    private static void TakeOut(SqliteConnection c, long id)
    {
        double? size; long parent; double occupancy; long count; double known, weights, weight;
        using (var cmd = Cmd(c, """
            SELECT i.size, p.id, p.occupancy, (SELECT COUNT(*) FROM items x WHERE x.parent_id = p.id),
                   (SELECT COALESCE(SUM(x.size), 0) FROM items x WHERE x.parent_id = p.id AND x.size IS NOT NULL),
                   (SELECT COALESCE(SUM(COALESCE(x.rel_size, 1)), 0) FROM items x WHERE x.parent_id = p.id AND x.size IS NULL),
                   COALESCE(i.rel_size, 1)
            FROM items i JOIN items p ON p.id = i.parent_id WHERE i.id = $id
            """, ("$id", id)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read() || r.IsDBNull(2)) return;   // no box, or the box has no occupancy set
            size = r.IsDBNull(0) ? null : r.GetDouble(0);
            parent = r.GetInt64(1); occupancy = r.GetDouble(2); count = r.GetInt64(3);
            known = r.GetDouble(4); weights = r.GetDouble(5); weight = r.GetDouble(6);
        }
        var share = LearnedShare(c, id, parent) ?? size ?? Math.Round(Math.Max(0, occupancy - known) * weight / Math.Max(weight, weights), 2);
        if (size is null) Cmd(c, "UPDATE items SET size = $s WHERE id = $id", ("$s", share), ("$id", id)).ExecuteNonQuery();
        var left = count <= 1 ? 0 : Math.Max(0, occupancy - share);
        Cmd(c, "UPDATE items SET occupancy = $o WHERE id = $p", ("$o", Math.Round(left, 2)), ("$p", parent)).ExecuteNonQuery();
    }

    /// <summary>After an item went into a box with occupancy set: the box gets fuller by the item's size (may overfill).</summary>
    private static void PutIn(SqliteConnection c, long id, long parentId)
    {
        var share = LearnedShare(c, id, parentId) ?? Cmd(c, "SELECT size FROM items WHERE id = $id", ("$id", id)).ExecuteScalar() as double?;
        if (share is double s)
            Cmd(c, "UPDATE items SET occupancy = ROUND(occupancy + $s, 2) WHERE id = $p AND occupancy IS NOT NULL",
                ("$s", s), ("$p", parentId)).ExecuteNonQuery();
    }

    /// <summary>
    /// % of the box the item takes: a typed size, or (relative size) / (learned box capacity).
    /// Null when the box capacity has not been learned yet.
    /// </summary>
    private static double? LearnedShare(SqliteConnection c, long id, long boxId)
    {
        using var cmd = Cmd(c, """
            SELECT CASE WHEN i.size_manual THEN i.size END, COALESCE(i.rel_size, i.rel_learned, 1), b.capacity
            FROM items i, items b WHERE i.id = $id AND b.id = $b
            """, ("$id", id), ("$b", boxId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        if (!r.IsDBNull(0)) return r.GetDouble(0);
        if (r.IsDBNull(2) || r.GetDouble(2) <= 0) return null;
        return Math.Round(100 * r.GetDouble(1) / r.GetDouble(2), 2);
    }

    /// <summary>
    /// "Measures" without measuring: every snapshot says  sum of relative sizes inside = (occupancy / 100) x box capacity.
    /// All snapshots together form a linear system; it is solved by least squares for every box capacity and every
    /// item's relative size (typed relative sizes are fixed). A weak pull toward 1 keeps items seen only a few times
    /// near normal size and sets the scale when nothing is typed. More snapshots, with items moving between boxes,
    /// give better values.
    /// </summary>
    private static void Learn(SqliteConnection c)
    {
        var obs = new List<(long Box, double Occ, long[] Items)>();
        using (var cmd = Cmd(c, """
            SELECT o.box_id, o.occupancy, group_concat(oi.item_id)
            FROM occupancy_obs o JOIN occupancy_obs_items oi ON oi.obs_id = o.id
            GROUP BY o.id ORDER BY o.id DESC LIMIT 2000
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) obs.Add((r.GetInt64(0), r.GetDouble(1), r.GetString(2).Split(',').Select(long.Parse).ToArray()));

        var typedSize = new Dictionary<long, double>();
        var unknownItems = new List<long>();
        foreach (var id in obs.SelectMany(o => o.Items).Distinct())
        {
            var rel = Cmd(c, "SELECT COALESCE(rel_size, -1) FROM items WHERE id = $id", ("$id", id)).ExecuteScalar();
            if (rel is null) continue;   // deleted since
            var value = Convert.ToDouble(rel);   // COALESCE gives an integer -1 when not typed
            if (value > 0) typedSize[id] = value; else unknownItems.Add(id);
        }
        obs = obs.Select(o => o with { Items = o.Items.Where(i => typedSize.ContainsKey(i) || unknownItems.Contains(i)).ToArray() })
                 .Where(o => o.Items.Length > 0 && o.Occ > 0).ToList();
        if (obs.Count == 0) return;

        // unknowns: relative size of each untyped item, then capacity of each box
        var index = new Dictionary<long, int>();
        foreach (var id in unknownItems) index[id] = index.Count;
        var boxes = obs.Select(o => o.Box).Distinct().ToList();
        var boxIndex = boxes.ToDictionary(b => b, b => index.Count + boxes.IndexOf(b));
        var n = index.Count + boxes.Count;

        // normal equations  (AᵀA) x = Aᵀb, built row by row
        var m = new double[n, n];
        var rhs = new double[n];
        void AddRow(List<(int Col, double Coef)> row, double b)
        {
            foreach (var (i, ci) in row)
            {
                foreach (var (j, cj) in row) m[i, j] += ci * cj;
                rhs[i] += ci * b;
            }
        }
        foreach (var o in obs)
        {
            // Σ untyped sizes − (occ/100)·capacity = −Σ typed sizes
            var row = o.Items.Where(index.ContainsKey).Select(i => (index[i], 1.0)).ToList();
            row.Add((boxIndex[o.Box], -o.Occ / 100));
            AddRow(row, -o.Items.Where(typedSize.ContainsKey).Sum(i => typedSize[i]));
        }
        const double pull = 0.05;   // weak prior: an item is "normal" (1) until snapshots say otherwise
        foreach (var (_, i) in index) AddRow([(i, pull)], pull);
        foreach (var b in boxes) m[boxIndex[b], boxIndex[b]] += 1e-9;   // keeps the system solvable

        var x = Solve(m, rhs);
        if (x is null) return;
        // nothing typed: only ratios are known, so scale everything to an average item size of 1
        if (typedSize.Count == 0 && index.Count > 0)
        {
            var mean = index.Values.Average(i => x[i]);
            if (mean > 0) for (var i = 0; i < n; i++) x[i] /= mean;
        }
        foreach (var (id, i) in index)
            Cmd(c, "UPDATE items SET rel_learned = $v WHERE id = $id", ("$v", Math.Round(Math.Clamp(x[i], 0.01, 1000), 3)), ("$id", id)).ExecuteNonQuery();
        foreach (var b in boxes)
            if (x[boxIndex[b]] > 0)
                Cmd(c, "UPDATE items SET capacity = $v WHERE id = $id", ("$v", Math.Round(x[boxIndex[b]], 3)), ("$id", b)).ExecuteNonQuery();
    }

    /// <summary>Gaussian elimination with partial pivoting; null if the system is singular.</summary>
    private static double[]? Solve(double[,] a, double[] b)
    {
        var n = b.Length;
        for (var col = 0; col < n; col++)
        {
            var pivot = col;
            for (var r = col + 1; r < n; r++) if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col])) pivot = r;
            if (Math.Abs(a[pivot, col]) < 1e-12) return null;
            if (pivot != col)
            {
                for (var k = 0; k < n; k++) (a[col, k], a[pivot, k]) = (a[pivot, k], a[col, k]);
                (b[col], b[pivot]) = (b[pivot], b[col]);
            }
            for (var r = col + 1; r < n; r++)
            {
                var f = a[r, col] / a[col, col];
                if (f == 0) continue;
                for (var k = col; k < n; k++) a[r, k] -= f * a[col, k];
                b[r] -= f * b[col];
            }
        }
        var x = new double[n];
        for (var r = n - 1; r >= 0; r--)
        {
            var sum = b[r];
            for (var k = r + 1; k < n; k++) sum -= a[r, k] * x[k];
            x[r] = sum / a[r, r];
        }
        return x;
    }

    /// <summary>True if <paramref name="candidate"/> is <paramref name="id"/> or one of its descendants.</summary>
    /// <summary>The item and everything inside it, at any depth.</summary>
    public List<Item> SelfAndDescendants(long id)
    {
        using var c = Open();
        return QueryItems(c, """
            WHERE i.id IN (WITH RECURSIVE t(id) AS (SELECT $id UNION ALL SELECT x.id FROM items x JOIN t ON x.parent_id = t.id) SELECT id FROM t)
            ORDER BY i.name COLLATE NOCASE
            """, ("$id", id));
    }

    /// <summary>Items that are used up, or at most <paramref name="fraction"/> of their max amount.</summary>
    public List<Item> LowStock(double fraction)
    {
        using var c = Open();
        return QueryItems(c, """
            WHERE i.quantity IS NOT NULL AND (i.quantity <= 0 OR (i.max_quantity > 0 AND i.quantity <= i.max_quantity * $f))
            ORDER BY i.name COLLATE NOCASE
            """, ("$f", fraction));
    }

    public bool IsSelfOrDescendant(long id, long candidate)
    {
        if (id == candidate) return true;
        return Path(candidate).Any(p => p.Id == id);
    }

    public void Delete(long id)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        TakeOut(c, id);
        Cmd(c, "DELETE FROM items WHERE id = $id", ("$id", id)).ExecuteNonQuery();
        Cmd(c, "DELETE FROM occupancy_obs_items WHERE obs_id IN (SELECT id FROM occupancy_obs WHERE box_id = $id)", ("$id", id)).ExecuteNonQuery();
        Cmd(c, "DELETE FROM occupancy_obs WHERE box_id = $id", ("$id", id)).ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>Marks items missing (keeps the first date) or found again.</summary>
    public void SetMissing(IEnumerable<long> ids, bool missing, long? seenIn = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Now();
        foreach (var id in ids)
            Cmd(c, missing
                    ? "UPDATE items SET missing_at = COALESCE(missing_at, $now), seen_in = COALESCE($seen, seen_in) WHERE id = $id"
                    : "UPDATE items SET missing_at = NULL, seen_in = NULL WHERE id = $id",
                ("$now", now), ("$seen", seenIn), ("$id", id)).ExecuteNonQuery();
        tx.Commit();
    }

    public List<Item> Missing()
    {
        using var c = Open();
        return QueryItems(c, "WHERE i.missing_at IS NOT NULL ORDER BY i.missing_at DESC");
    }

    public void MarkPrinted(IEnumerable<long> ids)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Now();
        foreach (var id in ids)
            Cmd(c, "UPDATE items SET printed_at = $now WHERE id = $id", ("$now", now), ("$id", id)).ExecuteNonQuery();
        tx.Commit();
    }

    public List<long> PhotoIds(long itemId)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT id FROM photos WHERE item_id = $id ORDER BY id", ("$id", itemId));
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    public long AddPhoto(long itemId, string mime, byte[] data)
    {
        using var c = Open();
        using var cmd = Cmd(c, "INSERT INTO photos (item_id, mime, data, created_at) VALUES ($i, $m, $d, $now) RETURNING id",
            ("$i", itemId), ("$m", mime), ("$d", data), ("$now", Now()));
        return (long)cmd.ExecuteScalar()!;
    }

    public (string Mime, byte[] Data)? GetPhoto(long id)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT mime, data FROM photos WHERE id = $id", ("$id", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), (byte[])r["data"]) : null;
    }

    public void DeletePhoto(long id)
    {
        using var c = Open();
        Cmd(c, "DELETE FROM photos WHERE id = $id", ("$id", id)).ExecuteNonQuery();
    }

    public Dictionary<string, string> GetSettings()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT key, value FROM settings");
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<string, string>();
        while (r.Read()) d[r.GetString(0)] = r.GetString(1);
        return d;
    }

    public void SetSetting(string key, string value)
    {
        using var c = Open();
        Cmd(c, "INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v",
            ("$k", key), ("$v", value)).ExecuteNonQuery();
    }

    private static string Now() => DateTime.UtcNow.ToString("O");

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static SqliteCommand Cmd(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }
}
