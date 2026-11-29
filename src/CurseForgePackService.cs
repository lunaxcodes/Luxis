using System.IO.Compression;
using System.Text.Json;

namespace Luxis;

/// <summary>Imports CurseForge modpack ZIP exports (manifest.json + overrides).</summary>
public sealed class CurseForgePackService
{
    private readonly MinecraftService _minecraft;
    private readonly CurseForgeService _curseforge;

    public CurseForgePackService(MinecraftService minecraft, CurseForgeService curseforge)
    {
        _minecraft = minecraft;
        _curseforge = curseforge;
    }

    public async Task<string> Import(string path)
    {
        if (!File.Exists(path)) throw new Exception("Modpack file not found.");
        if (!_curseforge.Configured)
            throw new Exception("Add your CurseForge API key in Settings → Content sources first.");

        using var zip = ZipFile.OpenRead(path);
        var manifestEntry = zip.GetEntry("manifest.json")
            ?? zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase)
                && !e.FullName.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase));
        if (manifestEntry == null)
            throw new Exception("Not a CurseForge modpack: manifest.json is missing. Export the pack as a .zip from the CurseForge app.");

        using var stream = manifestEntry.Open();
        using var doc = await JsonDocument.ParseAsync(stream);
        var root = doc.RootElement;
        var name = root.Str("name", Path.GetFileNameWithoutExtension(path));
        var mc = root.TryGetProperty("minecraft", out var m) && m.ValueKind == JsonValueKind.Object ? m : default;
        var version = mc.Str("version", "");

        string loader = "forge", loaderVersion = "";
        foreach (var item in mc.Items("modLoaders"))
        {
            var id = item.Str("id", "");
            var primary = !item.TryGetProperty("primary", out var pr) || pr.ValueKind != JsonValueKind.False;
            if (!primary || string.IsNullOrEmpty(id)) continue;
            var dash = id.IndexOf('-');
            loader = (dash > 0 ? id[..dash] : id).ToLowerInvariant();
            loaderVersion = dash > 0 ? id[(dash + 1)..] : "";
            break;
        }
        if (!new[] { "forge", "fabric", "quilt", "neoforge" }.Contains(loader)) { loader = "forge"; loaderVersion = ""; }

        var dir = _minecraft.InstanceDir(name);
        Directory.CreateDirectory(Path.Combine(dir, "mods"));
        var mods = new List<object>();
        var warnings = new List<string>();
        var projects = new Dictionary<string, string>();

        foreach (var f in root.Items("files"))
        {
            var projectId = f.Int("projectID").ToString();
            var fileId = f.Int("fileID").ToString();
            if (projectId == "0" || fileId == "0") continue;
            var required = !f.TryGetProperty("required", out var rq) || rq.ValueKind != JsonValueKind.False;
            try
            {
                using var fileDoc = JsonDocument.Parse(await _curseforge.FileJson(projectId, fileId));
                var file = fileDoc.RootElement;
                var fileName = Path.GetFileName(file.Str("fileName", ""));
                if (string.IsNullOrEmpty(fileName)) continue;

                if (!projects.TryGetValue(projectId, out var raw))
                {
                    try { raw = await _curseforge.ProjectJson(projectId); }
                    catch { raw = "{}"; }
                    projects[projectId] = raw;
                }
                using var projectDoc = JsonDocument.Parse(raw);
                var project = projectDoc.RootElement;
                var title = project.Str("name", project.Str("slug", projectId));
                var icon = project.TryGetProperty("links", out var links) ? links.Str("iconUrl", "") : "";

                var url = file.Str("downloadUrl", "");
                if (string.IsNullOrWhiteSpace(url)) url = await _curseforge.DownloadUrl(projectId, fileId);
                if (string.IsNullOrWhiteSpace(url)) throw new Exception("CurseForge returned no download URL");
                var sha1 = file.Items("hashes").FirstOrDefault(h => h.Int("algo") == 1).Str("value", "");
                await Util.Download(url, Path.Combine(dir, "mods", fileName), sha1, null, null, _curseforge.Key);

                mods.Add(new
                {
                    id = Path.GetFileNameWithoutExtension(fileName),
                    title,
                    file = fileName,
                    v = file.Str("displayName", ""),
                    on = required,
                    source = "curseforge",
                    projectId,
                    cfFileId = fileId,
                    sha1,
                    icon
                });
            }
            catch (Exception ex) { warnings.Add($"{projectId}/{fileId}: {Util.Truncate(ex.Message, 100)}"); }
        }

        int overrides = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(entry.Name)) continue;
            var rel = entry.FullName["overrides/".Length..].Replace('/', Path.DirectorySeparatorChar);
            if (rel.Split(Path.DirectorySeparatorChar).Any(x => x == "..")) continue;
            var target = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var src = entry.Open();
            using var dst = File.Create(target);
            src.CopyTo(dst);
            overrides++;
        }

        return Util.Json(new { name, version, loader, loaderVersion, mods, overrides, warnings, fileCount = mods.Count });
    }
}
