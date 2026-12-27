using System.ComponentModel;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using StorageDb.Data;

namespace StorageDb;

/// <summary>
/// MCP tools for AI agents (Claude Code): search, read and edit the inventory.
/// Served at /mcp, from this PC only. No delete and no printing on purpose.
/// </summary>
[McpServerToolType]
public class McpTools(Db db)
{
    // ---- read ----

    [McpServerTool(Name = "search_items", ReadOnly = true)]
    [Description("Search the inventory by text (name, description, codes, tags, materials), or list items with a tag or material. Returns items with their location.")]
    public object SearchItems(
        [Description("Text to search for")] string? query = null,
        [Description("Only items with this tag")] string? tag = null,
        [Description("Only items of this material")] string? material = null)
    {
        var items = !string.IsNullOrWhiteSpace(tag) ? db.ByLabel(LabelKind.Tag, tag.Trim())
            : !string.IsNullOrWhiteSpace(material) ? db.ByLabel(LabelKind.Material, material.Trim())
            : !string.IsNullOrWhiteSpace(query) ? db.Search(query.Trim())
            : throw new McpException("Give a query, tag or material.");
        return items.Select(Brief);
    }

    [McpServerTool(Name = "get_item", ReadOnly = true)]
    [Description("One item with its location path and what is inside it. Accepts an ID number, a sticker code like SDB-000123, or an EAN/UPC code.")]
    public object GetItem([Description("ID, sticker code or EAN/UPC")] string idOrCode)
    {
        var item = Resolve(idOrCode);
        return new
        {
            Item = Full(item),
            Location = LocationOf(item.Id),
            Contents = db.Children(item.Id).Select(Brief),
        };
    }

    [McpServerTool(Name = "list_contents", ReadOnly = true)]
    [Description("What is directly inside a box/shelf/room. Without an ID: the top-level places.")]
    public object ListContents([Description("ID or sticker code of the container; empty for top level")] string? idOrCode = null) =>
        db.Children(string.IsNullOrWhiteSpace(idOrCode) ? null : Resolve(idOrCode).Id).Select(Brief);

    [McpServerTool(Name = "low_stock", ReadOnly = true)]
    [Description("Items that are used up or running low (amount at or below the given share of their max amount). Use to plan orders.")]
    public object LowStock([Description("Share of max amount counted as low, 0-1 (default 0.25)")] double fraction = 0.25) =>
        db.LowStock(Math.Clamp(fraction, 0, 1)).Select(Brief);

    [McpServerTool(Name = "missing_items", ReadOnly = true)]
    [Description("Items marked as missing (not found during stocktaking).")]
    public object MissingItems() => db.Missing().Select(Brief);

    [McpServerTool(Name = "stock_value", ReadOnly = true)]
    [Description("Value of an item and everything inside it (amount x price per piece), plus items in it that have an amount but no price yet.")]
    public object StockValue([Description("ID or sticker code of the box/shelf/item")] string idOrCode)
    {
        var all = db.SelfAndDescendants(Resolve(idOrCode).Id);
        var priced = all.Where(i => i.UnitPrice is not null && i.Quantity is not null).ToList();
        return new
        {
            TotalCzk = Math.Round(priced.Sum(i => i.Quantity!.Value * i.UnitPrice!.Value), 2),
            PricedItems = priced.Select(i => new { i.Id, Code = Code(i.Id), i.Name, i.Quantity, i.UnitPrice, ValueCzk = Math.Round(i.Quantity!.Value * i.UnitPrice!.Value, 2) }),
            MissingPrice = all.Where(i => i.Quantity is not null && i.UnitPrice is null).Select(Brief),
        };
    }

    [McpServerTool(Name = "list_labels", ReadOnly = true)]
    [Description("All tags and materials in use, with counts. Use to stay consistent when adding items.")]
    public object ListLabels() => new { Tags = db.Labels(LabelKind.Tag), Materials = db.Labels(LabelKind.Material) };

    // ---- write ----

    [McpServerTool(Name = "create_item")]
    [Description("Add a new item (part, box, shelf...). Prints nothing; the sticker shows up in the app's 'To print' list.")]
    public object CreateItem(
        string name,
        [Description("ID or sticker code of the box it goes into")] string? inside = null,
        string? description = null,
        [Description("Amount in stock")] double? quantity = null,
        [Description("Amount when full, for low-stock checks")] double? maxQuantity = null,
        [Description("Purchase price of one piece in CZK")] double? unitPrice = null,
        string[]? tags = null, string[]? materials = null,
        [Description("EAN/UPC or other product codes")] string[]? codes = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new McpException("Name is required.");
        CheckNotNegative(quantity, maxQuantity, unitPrice);
        long? parent = string.IsNullOrWhiteSpace(inside) ? null : Resolve(inside).Id;
        var id = db.Create(name.Trim(), description?.Trim() ?? "", parent, quantity, maxQuantity, null, null, null,
            materials ?? [], codes ?? [], tags ?? [], unitPrice);
        return Full(db.Get(id)!);
    }

    [McpServerTool(Name = "update_item")]
    [Description("Change fields of an item. Only the fields you pass are changed; tags/materials/codes given here replace the old lists.")]
    public object UpdateItem(
        [Description("ID or sticker code")] string idOrCode,
        string? name = null, string? description = null,
        double? quantity = null, double? maxQuantity = null,
        [Description("Purchase price of one piece in CZK")] double? unitPrice = null,
        string[]? tags = null, string[]? materials = null, string[]? codes = null)
    {
        var i = Resolve(idOrCode);
        CheckNotNegative(quantity, maxQuantity, unitPrice);
        db.Update(i.Id, string.IsNullOrWhiteSpace(name) ? i.Name : name.Trim(), description?.Trim() ?? i.Description, i.ParentId,
            quantity ?? i.Quantity, maxQuantity ?? i.MaxQuantity, i.Occupancy, i.SizeManual ? i.Size : null, i.RelSize,
            materials ?? i.Materials, codes ?? i.Codes, tags ?? i.Tags, unitPrice ?? i.UnitPrice);
        return Full(db.Get(i.Id)!);
    }

    [McpServerTool(Name = "adjust_quantity")]
    [Description("Add to or take from an item's amount (e.g. -3 when parts are used for a project). Never goes below 0.")]
    public object AdjustQuantity([Description("ID or sticker code")] string idOrCode, [Description("Change, e.g. -3 or 10")] double delta)
    {
        var i = Resolve(idOrCode);
        db.AdjustQuantity(i.Id, delta);
        return Full(db.Get(i.Id)!);
    }

    [McpServerTool(Name = "move_item")]
    [Description("Move an item into another box/shelf, or to the top level when 'into' is empty.")]
    public object MoveItem([Description("ID or sticker code of the item")] string idOrCode, [Description("ID or sticker code of the target; empty = top level")] string? into = null)
    {
        var i = Resolve(idOrCode);
        long? target = string.IsNullOrWhiteSpace(into) ? null : Resolve(into).Id;
        if (target is long t && db.IsSelfOrDescendant(i.Id, t)) throw new McpException("An item cannot be placed inside itself.");
        db.SetParent(i.Id, target);
        return new { Item = Brief(db.Get(i.Id)!), Location = LocationOf(i.Id) };
    }

    // ---- helpers ----

    (string Prefix, int Digits) IdFormat()
    {
        var s = db.GetSettings();
        return (s.GetValueOrDefault("idPrefix", "SDB-"), int.TryParse(s.GetValueOrDefault("idDigits"), out var d) ? d : 6);
    }

    string Code(long id)
    {
        var (prefix, digits) = IdFormat();
        return prefix + id.ToString(new string('0', Math.Max(1, digits)));
    }

    string LocationOf(long id) => string.Join(" > ", db.Path(id).Where(p => p.Id != id).Select(p => p.Name));

    object Brief(Item i) => new { i.Id, Code = Code(i.Id), i.Name, i.Quantity, i.MaxQuantity, i.UnitPrice, Location = LocationOf(i.Id), i.ChildCount, Missing = i.MissingAt is not null };

    object Full(Item i) => new
    {
        i.Id, Code = Code(i.Id), i.Name, i.Description, i.ParentId, i.Quantity, i.MaxQuantity, i.UnitPrice,
        i.Tags, i.Materials, i.Codes, i.ChildCount, i.MissingAt, i.UpdatedAt, Location = LocationOf(i.Id),
    };

    static void CheckNotNegative(params double?[] values)
    {
        if (values.Any(v => v < 0)) throw new McpException("Amounts and prices cannot be negative.");
    }

    /// <summary>ID number, own sticker code (SDB-000123) or an alternate code (EAN/UPC).</summary>
    Item Resolve(string idOrCode)
    {
        var code = idOrCode.Trim();
        var (prefix, _) = IdFormat();
        long? id = null;
        if (prefix.Length > 0 && code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && long.TryParse(code[prefix.Length..], out var p)) id = p;
        else if (Regex.IsMatch(code, @"^\d{1,9}$")) id = long.Parse(code);
        if (id is long n && db.Get(n) is { } byId) return byId;

        var variants = new List<string> { code };
        if (Regex.IsMatch(code, @"^\d{12}$")) variants.Add("0" + code);
        if (Regex.IsMatch(code, @"^0\d{12}$")) variants.Add(code[1..]);
        var byCode = db.ByCode(variants);
        return byCode.Count switch
        {
            1 => byCode[0],
            0 => throw new McpException($"No item for '{code}'."),
            _ => throw new McpException($"'{code}' matches several items: " + string.Join(", ", byCode.Select(i => $"{Code(i.Id)} {i.Name}"))),
        };
    }
}
