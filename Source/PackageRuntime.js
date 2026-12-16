const fs = require("node:fs");
const path = require("node:path");

const [ucrt, pacmanDb, engine, stage] = process.argv.slice(2).map((value) => path.resolve(value));
const runtime = path.join(stage, "runtime");
const pluginDir = "lib/gstreamer-1.0";
const bin = path.join(ucrt, "bin");

function imports(filename) {
    const file = fs.readFileSync(filename);
    const pe = file.readUInt32LE(0x3c);
    if (file.toString("ascii", pe, pe + 4) !== "PE\0\0") throw new Error("Invalid PE file: " + filename);
    const optional = pe + 24;
    if (file.readUInt16LE(optional) !== 0x20b) throw new Error("Expected x64 PE: " + filename);
    const sectionTable = optional + file.readUInt16LE(pe + 20);
    const sectionCount = file.readUInt16LE(pe + 6);
    const directories = optional + 112;

    function offset(rva) {
        for (let i = 0; i < sectionCount; ++i) {
            const section = sectionTable + 40 * i;
            const address = file.readUInt32LE(section + 12);
            const rawSize = file.readUInt32LE(section + 16);
            if (address <= rva && rva - address < rawSize) {
                return file.readUInt32LE(section + 20) + rva - address;
            }
        }
        throw new Error("Unmapped RVA " + rva + " in " + filename);
    }

    const result = new Set();
    for (const [index, recordSize, nameOffset] of [[1, 20, 12], [13, 32, 4]]) {
        const table = file.readUInt32LE(directories + 8 * index);
        if (!table) continue;
        for (let record = offset(table); ; record += recordSize) {
            const nameAddress = file.readUInt32LE(record + nameOffset);
            if (!nameAddress) break;
            if (index === 13 && !(file.readUInt32LE(record) & 1)) throw new Error("Unexpected delay import format");
            const start = offset(nameAddress);
            result.add(file.toString("ascii", start, file.indexOf(0, start)));
        }
    }
    return result;
}

const available = new Map(fs.readdirSync(bin).map((name) => [name.toLowerCase(), name]));
const dependencies = new Set();
const files = new Set();
const windows = path.join(process.env.SystemRoot, "System32");

function include(relativeName, source = path.join(ucrt, relativeName)) {
    if (files.has(relativeName)) return;
    files.add(relativeName);
    if (source.startsWith(ucrt + path.sep)) dependencies.add(relativeName);
    const target = path.join(runtime, relativeName);
    fs.mkdirSync(path.dirname(target), {recursive: true});
    fs.copyFileSync(source, target);

    for (const name of imports(source)) {
        const lower = name.toLowerCase();
        if (/^(api|ext)-ms-win-/.test(lower)) continue;
        if (available.has(lower)) include("bin/" + available.get(lower));
        else if (!fs.existsSync(path.join(windows, name))) throw new Error("Unresolved " + name + " imported by " + relativeName);
    }
}

include("bin/uxplay.exe", engine);
include("libexec/gstreamer-1.0/gst-plugin-scanner.exe");
for (const plugin of [
    "app", "coreelements", "audioconvert", "audioresample", "volume", "replaygain", "level", "wasapi", "libav",
    "autodetect", "playback", "videoparsersbad", "videoconvertscale", "videofilter", "d3d11",
]) {
    include(pluginDir + "/libgst" + plugin + ".dll");
}

function fields(filename) {
    const values = new Map();
    for (const block of fs.readFileSync(filename, "utf8").trim().split(/\r?\n\r?\n/)) {
        const [key, ...lines] = block.split(/\r?\n/);
        values.set(key, lines);
    }
    return values;
}

// Record the exact MSYS2 source packages and carry through the installed notices.
const sourceRows = [];
const notices = path.join(stage, "Licenses");
fs.mkdirSync(notices, {recursive: true});
for (const pkg of fs.readdirSync(pacmanDb, {withFileTypes: true}).filter((entry) => entry.isDirectory())) {
    const installed = path.join(pacmanDb, pkg.name);
    const packageFiles = fields(path.join(installed, "files")).get("%FILES%") || [];
    const copied = packageFiles.filter((file) => file.startsWith("ucrt64/") && dependencies.delete(file.slice(7)));
    if (!copied.length) continue;
    const info = fields(path.join(installed, "desc"));
    const name = info.get("%NAME%")[0];
    const version = info.get("%VERSION%")[0];
    const base = (info.get("%BASE%") || [name])[0].replace("mingw-w64-ucrt-x86_64-", "mingw-w64-");
    const source = "https://repo.msys2.org/mingw/sources/" + base + "-" + version.replace(/^\d+:/, "") + ".src.tar.zst";
    sourceRows.push([name, version, source, "https://packages.msys2.org/packages/" + name, copied.join(", ")]);
    for (const file of packageFiles.filter((entry) => entry.startsWith("ucrt64/share/licenses/") && !entry.endsWith("/"))) {
        const relative = file.slice("ucrt64/share/licenses/".length);
        const target = path.join(notices, relative);
        fs.mkdirSync(path.dirname(target), {recursive: true});
        fs.copyFileSync(path.join(ucrt, file.slice(7)), target);
    }
}
if (dependencies.size) throw new Error("Package ownership missing for: " + [...dependencies].join(", "));
fs.writeFileSync(path.join(notices, "MSYS2-sources.tsv"),
    "Package\tVersion\tSource archive\tPackage page\tRuntime files\n" +
    sourceRows.sort((a, b) => a[0].localeCompare(b[0])).map((row) => row.join("\t")).join("\n") + "\n");
console.log("Packaged " + files.size + " runtime files from " + sourceRows.length + " MSYS2 packages.");
