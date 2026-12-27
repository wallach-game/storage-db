# storage-db

Simple storage / inventory web app. One self-contained exe, SQLite database,
prints item stickers on a Sewoo receipt printer, phone works as scanner/terminal.

## Use

- **Desktop shortcut "Storage"** → starts `app\storage-db.exe --open` (server
  window minimized) and opens the app in its own window. Clicking it again while
  the server runs just opens another window.
- Data lives next to the exe: `app\storage.db` (items + photos), `app\ca.pfx`,
  `app\https.pfx`. Back up `storage.db` (copy it while the app is closed).
- Ports: `http://<pc>:8180` and `https://<pc>:8443` (`--HttpPort=`, `--HttpsPort=`,
  `--DataDir=` to change).

### Phone setup (once per phone)

Settings page → "Install on a phone":
1. Scan the QR code → installs the local CA certificate (makes HTTPS trusted;
   needed for camera and "Add to Home screen").
2. Open `https://<pc-ip>:8443/`, then browser menu → Install app / Add to Home screen.

Windows Firewall must allow inbound TCP 8180 + 8443 for phones to connect.

## Features

- Items: name, description, photos, parent item (tree), amount / max amount,
  tags, materials, product codes (EAN/UPC), search over all of them.
- Item actions: rename (+ reprint), duplicate (+ print), empty into another item,
  move, scan items into.
- New item: location picker (recent / most used / search / scan).
- EAN lookup: name + picture suggestions via DuckDuckGo HTML search and the
  result pages' preview images (server fetches public addresses only).
- Scanners: phone camera, keyboard-wedge USB/Bluetooth scanners (fast key burst
  + Enter), and the phone as remote scanner for the PC (forms, move/into/empty).
  Items with an EAN don't need our sticker (not listed in "To print").
- Stickers: DataMatrix + ID + name, ~9 mm, raster ESC/POS. Print single,
  everything inside an item, or all not-yet-printed.
- Photos: DSLR via HDMI capture card ("Capture photo": live view + one button),
  phone camera / gallery upload.
- Scanning (phone camera): open item, "Scan items into" a container,
  "Move (scan target)".
- Remote scanning: every scan is broadcast; browsers with "Following scans" (📡,
  default on for PC) open the scanned item — scan with the phone, capture with the DSLR.
- Dark mode (auto / dark / light), installable PWA.
- Price per piece (CZK) on items: edit form, item page shows stock value.

## MCP (AI agents)

`http://localhost:8180/mcp` (Streamable HTTP, `McpTools.cs`), only from this PC (403 from the LAN).
Registered in Claude Code: `claude mcp add --transport http --scope user storage-db http://localhost:8180/mcp`.
The app must be running. Tools: search_items, get_item, list_contents, low_stock, missing_items,
stock_value, list_labels, create_item, update_item, adjust_quantity, move_item. No delete, no printing.

## Printer

- **Sewoo LK-TL322**, USB (`USB002`), Windows queue **`Sewoo`** with the
  "Generic / Text Only" driver (RAW passthrough). Printer name is in Settings.
- Batch printing without blank lead: set "Head-to-cutter distance" in Settings
  (measure with "Print calibration ruler": the mm label where the first cut lands).
  Empty = each sticker fed and cut separately.

## Build

```
dotnet run --project src/StorageDb                       # dev
dotnet publish src/StorageDb -c Release -o app           # single exe -> app\storage-db.exe
```

### Docker (Linux host)

```
docker compose up -d --build
```

Data is in the `data` volume (`/data` in the container). Label printing uses the
Windows print spooler, so it does **not** work in the container; everything else
is meant to run there. The `Jenkinsfile` builds the image and smoke-tests it.

Stack: ASP.NET Core minimal API (.NET 10), Microsoft.Data.Sqlite, SkiaSharp
(sticker rendering), ZXing.Net (DataMatrix/QR), vanilla JS UI embedded in the exe,
zxing-js as scanner fallback (iPhone).
