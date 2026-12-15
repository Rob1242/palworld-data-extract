using System.Diagnostics;
using CUE4Parse.Compression;
using CUE4Parse.FileProvider;
using CUE4Parse.MappingsProvider;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Serilog;

namespace PalworldAtlas.Extractor;

internal sealed class PakWorkspace : IDisposable
{
    private readonly DefaultFileProvider _provider;
    private readonly string _pakDirectory;
    private readonly Dictionary<string, UDataTable?> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    public PakWorkspace(string pakDirectory, string? mappingsPath)
    {
        _pakDirectory = pakDirectory;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Warning().WriteTo.Console().CreateLogger();
        OodleHelper.Initialize();
        _provider = new DefaultFileProvider(pakDirectory, SearchOption.AllDirectories,
            new VersionContainer(EGame.GAME_UE5_1), StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(mappingsPath))
            _provider.MappingsContainer = new FileUsmapTypeMappingsProvider(mappingsPath);
        _provider.Initialize();
        _provider.Mount();
        _provider.LoadVirtualPaths();
    }

    public long PakBytes => Directory.EnumerateFiles(_pakDirectory, "*.pak", SearchOption.AllDirectories)
        .Sum(path => new FileInfo(path).Length);

    public bool PackageExists(string packagePath)
    {
        var needle = $"{packagePath}.uasset";
        return _provider.Files.Any(file => file.Key.Equals(needle, StringComparison.OrdinalIgnoreCase));
    }

    public UDataTable? LoadFirst(TableSpec spec)
    {
        foreach (var path in spec.PackagePaths)
        {
            var table = Load(path);
            if (table is not null) return table;
        }
        return null;
    }

    public IReadOnlyList<UDataTable> LoadAll(TableSpec spec) => spec.PackagePaths
        .Select(Load)
        .Where(table => table is not null)
        .Cast<UDataTable>()
        .ToArray();

    public UDataTable? Load(string packagePath)
    {
        if (_tables.TryGetValue(packagePath, out var cached)) return cached;
        if (!PackageExists(packagePath))
        {
            _tables[packagePath] = null;
            return null;
        }
        try
        {
            var table = _provider.LoadPackageObject<UDataTable>(packagePath);
            _tables[packagePath] = table;
            return table;
        }
        catch (Exception exception)
        {
            _errors[packagePath] = $"{exception.GetType().Name}: {exception.Message}";
            _tables[packagePath] = null;
            return null;
        }
    }

    public SourceTableStatus Probe(TableSpec spec)
    {
        var presentPath = spec.PackagePaths.FirstOrDefault(PackageExists);
        if (presentPath is null)
            return new SourceTableStatus(spec.Name, null, false, false, 0, [], "Package not present in the dedicated server PAK");

        var table = Load(presentPath);
        if (table is null)
            return new SourceTableStatus(spec.Name, presentPath, true, false, 0, [], _errors.GetValueOrDefault(presentPath, "Unable to deserialize table"));

        var sampleFields = table.RowMap.Values.Take(3)
            .SelectMany(row => new RowReader(row).FieldNames)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToArray();
        return new SourceTableStatus(spec.Name, presentPath, true, true, table.RowMap.Count, sampleFields, null);
    }

    // Writes every data table (shared tables plus ja/en text) as JSON, the list of packaged files, and the failures.
    public (int Written, int Failed) DumpTables(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        File.WriteAllLines(Path.Combine(outputDirectory, "files.txt"),
            _provider.Files.Select(file => $"{file.Value.Size}\t{file.Key}").Order(StringComparer.Ordinal));
        var failures = new List<string>();
        var written = 0;
        foreach (var key in _provider.Files.Keys.Where(IsTable).Order(StringComparer.Ordinal).ToArray())
        {
            var package = key[..^".uasset".Length];
            try
            {
                var json = JsonConvert.SerializeObject(_provider.LoadPackage(package).GetExports(), Formatting.None);
                var target = Path.Combine(outputDirectory, $"{package}.json");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, json);
                written++;
            }
            catch (Exception exception)
            {
                failures.Add($"{package}\t{exception.GetType().Name}: {exception.Message}");
            }
        }
        File.WriteAllLines(Path.Combine(outputDirectory, "failures.txt"), failures);
        return (written, failures.Count);
    }

    // Writes one JSON line per blueprint actor placed in the main world: cell, class, name, location, properties.
    public (int Written, int Failed) DumpPlacements(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var failures = new List<string>();
        var written = 0;
        using var writer = new StreamWriter(Path.Combine(outputDirectory, "placements.jsonl"));
        foreach (var file in _provider.Files
            .Where(file => file.Key.Contains("/Maps/MainWorld_5/", StringComparison.OrdinalIgnoreCase)
                && file.Key.EndsWith(".umap", StringComparison.OrdinalIgnoreCase))
            .OrderBy(file => file.Key, StringComparer.Ordinal).ToArray())
        {
            var cell = Path.GetFileNameWithoutExtension(file.Key);
            try
            {
                foreach (var export in _provider.LoadPackage(file.Value).ExportsLazy)
                {
                    try
                    {
                        var actor = export.Value;
                        if (!actor.ExportType.StartsWith("BP_", StringComparison.OrdinalIgnoreCase)
                            || !actor.TryGetValue(out UObject root, "RootComponent")) continue;
                        var location = root.GetOrDefault<FVector>("RelativeLocation");
                        writer.WriteLine(JsonConvert.SerializeObject(new
                        {
                            cell, type = actor.ExportType, name = actor.Name,
                            x = location.X, y = location.Y, z = location.Z,
                            attached = root.TryGetValue(out UObject _, "AttachParent"),
                            actor,
                        }, Formatting.None));
                        written++;
                    }
                    catch (Exception exception)
                    {
                        failures.Add($"{cell}\t{exception.GetType().Name}: {exception.Message}");
                    }
                }
            }
            catch (Exception exception)
            {
                failures.Add($"{cell}\t{exception.GetType().Name}: {exception.Message}");
            }
        }
        File.WriteAllLines(Path.Combine(outputDirectory, "placement-failures.txt"), failures);
        return (written, failures.Count);
    }

    private static bool IsTable(string key)
    {
        if (!key.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) return false;
        if (key.Contains("/L10N/", StringComparison.OrdinalIgnoreCase)
            && !key.Contains("/L10N/ja/", StringComparison.OrdinalIgnoreCase)
            && !key.Contains("/L10N/en/", StringComparison.OrdinalIgnoreCase)) return false;
        return key.Contains("/DataTable/", StringComparison.OrdinalIgnoreCase)
            // Quest rows only point at blueprints; the text ids, rewards and next quest live there.
            || key.Contains("/Blueprint/Quest/", StringComparison.OrdinalIgnoreCase)
            || key.Contains("BossBattle", StringComparison.OrdinalIgnoreCase) && key.Contains("/Blueprint/", StringComparison.OrdinalIgnoreCase)
            || key.Contains("BossTower", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(key).StartsWith("DT_", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        _provider.Dispose();
        Log.CloseAndFlush();
    }
}

internal static class ProbeRunner
{
    public static ProbeReport Run(string pakDirectory, string? mappingsPath, string buildId)
    {
        var started = DateTimeOffset.UtcNow;
        var process = Process.GetCurrentProcess();
        using var workspace = new PakWorkspace(pakDirectory, mappingsPath);
        var tables = AssetCatalog.All.Select(workspace.Probe).ToArray();
        var required = AssetCatalog.All.Where(spec => spec.Required).Select(spec => spec.Name).ToHashSet();
        var passed = tables.Where(table => required.Contains(table.Name)).All(table => table.Parsed && table.RowCount > 0);
        var notes = new List<string>();
        if (string.IsNullOrWhiteSpace(mappingsPath))
            notes.Add("No mappings file was supplied. Palworld unversioned properties may prevent row deserialization.");
        if (!tables.Single(table => table.Name == AssetCatalog.MapMetadata.Name).Present)
            notes.Add("Client-only map metadata is absent; the checked Palpagos transform will be used and unsupported regions remain unpublished.");

        return new ProbeReport(
            buildId,
            started,
            DateTimeOffset.UtcNow,
            workspace.PakBytes,
            process.PeakWorkingSet64,
            !string.IsNullOrWhiteSpace(mappingsPath),
            passed,
            tables,
            notes);
    }
}
