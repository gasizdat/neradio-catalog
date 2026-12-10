// Builds neradio's station catalog from IPRD's catalog.json.
//   dotnet run build/build.cs -- <IPRD catalog.json> <ids.json> <stations.json>
//   dotnet run build/build.cs -- --test

#:property PublishAot=false

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

return args switch
{
    ["--test"] => Tests.Run(Path.Combine(AppContext.GetData("EntryPointFileDirectoryPath") as string ?? ".", "fixtures")),
    [var catalogPath, var idsPath, var stationsPath] => Catalog.BuildFiles(catalogPath, idsPath, stationsPath),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("Usage: dotnet run build/build.cs -- <IPRD catalog.json> <ids.json> <stations.json> | --test");
    return 2;
}

record IprdStation(string Name, string Url, string? Logo, string[] Genres, string Country);

record IdEntry(Guid Id, string Name, string Country, bool Listed);

record CatalogStation(Guid Id, IprdStation Station);

static class Catalog
{
    const double FailedReliability = 0.3;

    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static int BuildFiles(string catalogPath, string idsPath, string stationsPath)
    {
        IprdStation[] stations;
        try
        {
            var iprd = File.ReadAllText(catalogPath);
            stations = ReadIprd(iprd);
        }
        catch (FormatException e)
        {
            Console.Error.WriteLine($"IPRD's catalog isn't as expected: {e.Message}");
            return 1;
        }

        var ids = File.Exists(idsPath) ? ReadIds(File.ReadAllText(idsPath)) : new Dictionary<string, IdEntry>();
        var catalog = AssignIds(stations, ids);
        File.WriteAllText(stationsPath, WriteStations(catalog));
        File.WriteAllText(idsPath, WriteIds(ids));
        Console.WriteLine($"{catalog.Length} stations written to {stationsPath}.");
        return 0;
    }

    // Kept: stations whose stream passed IPRD's check or wasn't checked. Dropped: those that failed,
    // and an entry whose normalized URL an earlier entry already has. Ordered by country code, then
    // IPRD's order, so a release differs from the last only where IPRD changed.
    public static IprdStation[] ReadIprd(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("not a JSON object");
        var entries = root["stations"] as JsonArray ?? throw new FormatException("no stations array");
        var urls = new HashSet<string>();
        var kept = new List<IprdStation>();
        foreach (var entry in entries)
        {
            var stream = entry?["streams"]?[0] ?? throw new FormatException("a station without streams");
            var reliability = stream["reliability"]?.GetValue<double>() ?? throw new FormatException("a stream without reliability");
            var source = entry["source"]?.GetValue<string>() ?? throw new FormatException("a station without source");
            var name = entry["name"]?.GetValue<string>().Trim() ?? "";
            var url = stream["url"]?.GetValue<string>() ?? "";
            if (reliability == FailedReliability || name.Length == 0 || !IsHttp(url))
            {
                continue;
            }

            var uri = new Uri(url);
            if (!urls.Add(Normalize(uri)))
            {
                continue;
            }

            var logo = entry["logo"]?.GetValue<string>();
            var genres = entry["genres"]?.AsArray().Select(genre => genre!.GetValue<string>()).ToArray() ?? [];
            kept.Add(new IprdStation(name, url, IsHttp(logo) ? logo : null, genres, CountryOf(source)));
        }

        return kept.OrderBy(station => station.Country, StringComparer.Ordinal).ToArray();
    }

    // Station-lists' normalization, as Neradio.Core's StreamUrl has it: Uri has already lowercased
    // the host and dropped a default port, and leaving the scheme out makes http and https equal.
    public static string Normalize(Uri url)
    {
        var path = url.AbsolutePath.TrimEnd('/');
        return url.Authority + path + url.Query;
    }

    // 1. Same normalized URL: the station keeps its ID.
    // 2. Moved: a station that step 1 didn't match takes the ID of a last-release entry whose URL is
    //    gone, when that entry is the only one with its name, ignoring case, and country, and the
    //    station is the only unmatched one with them. Both counts are over the whole build, so the
    //    result doesn't depend on the order.
    // 3. Otherwise, a new UUID.
    // `ids` is updated in place: every station of this build is listed, every other entry isn't.
    public static CatalogStation[] AssignIds(IprdStation[] stations, Dictionary<string, IdEntry> ids)
    {
        var keys = stations.Select(station => Normalize(new Uri(station.Url))).ToArray();
        var current = keys.ToHashSet();
        var gone = ids.Where(pair => pair.Value.Listed && !current.Contains(pair.Key))
            .ToLookup(pair => NameKey(pair.Value.Name, pair.Value.Country), StringComparer.OrdinalIgnoreCase);
        var unmatched = stations.Where((_, i) => !ids.ContainsKey(keys[i]))
            .ToLookup(station => NameKey(station.Name, station.Country), StringComparer.OrdinalIgnoreCase);

        var catalog = new CatalogStation[stations.Length];
        for (var i = 0; i < stations.Length; i++)
        {
            var station = stations[i];
            Guid id;
            if (ids.TryGetValue(keys[i], out var known))
            {
                id = known.Id;
            }
            else
            {
                var nameKey = NameKey(station.Name, station.Country);
                var candidates = gone[nameKey].ToArray();
                if (candidates is [var moved] && unmatched[nameKey].Count() == 1)
                {
                    id = moved.Value.Id;
                    ids.Remove(moved.Key);
                }
                else
                {
                    id = Guid.NewGuid();
                }
            }

            catalog[i] = new CatalogStation(id, station);
        }

        foreach (var (key, entry) in ids)
        {
            ids[key] = entry with { Listed = false };
        }

        for (var i = 0; i < stations.Length; i++)
        {
            ids[keys[i]] = new IdEntry(catalog[i].Id, stations[i].Name, stations[i].Country, true);
        }

        return catalog;
    }

    public static string WriteStations(IEnumerable<CatalogStation> catalog)
    {
        var lines = catalog.Select(entry =>
        {
            var node = new JsonObject
            {
                ["id"] = entry.Id.ToString(),
                ["name"] = entry.Station.Name,
                ["streams"] = new JsonArray(entry.Station.Url),
            };
            if (entry.Station.Logo is { } logo)
            {
                node["logo"] = logo;
            }

            if (entry.Station.Genres.Length > 0)
            {
                node["genres"] = new JsonArray(entry.Station.Genres.Select(genre => (JsonNode)genre!).ToArray());
            }

            node["country"] = entry.Station.Country;
            return node.ToJsonString(Json);
        });
        return "{\"version\":1,\"stations\":[\n" + string.Join(",\n", lines) + "\n]}\n";
    }

    public static Dictionary<string, IdEntry> ReadIds(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, IdEntry>>(json, Json)!;

    // One entry per line, sorted, so a commit's diff shows only what changed.
    public static string WriteIds(Dictionary<string, IdEntry> ids)
    {
        var lines = ids.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => JsonSerializer.Serialize(pair.Key, Json) + ":" + JsonSerializer.Serialize(pair.Value, Json));
        return "{\n" + string.Join(",\n", lines) + "\n}\n";
    }

    static string NameKey(string name, string country) => country + "\n" + name;

    // IPRD's source is the file that lists the station, as streams/<country code>/<file>.m3u.
    static string CountryOf(string source)
    {
        var parts = source.Split('/');
        if (parts is not ["streams", { Length: 2 } code, _])
        {
            throw new FormatException($"a source that isn't streams/<country>/<file>: {source}");
        }

        return code.ToUpperInvariant();
    }

    static bool IsHttp(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}

static class Tests
{
    static int failures;

    public static int Run(string fixtures)
    {
        var release1 = Catalog.ReadIprd(File.ReadAllText(Path.Combine(fixtures, "release1.json")));
        var release2 = Catalog.ReadIprd(File.ReadAllText(Path.Combine(fixtures, "release2.json")));
        var ids = new Dictionary<string, IdEntry>();
        var firstCatalog = Catalog.AssignIds(release1, ids);
        var first = firstCatalog.GroupBy(s => s.Station.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Id);
        var firstIds = firstCatalog.Select(s => s.Id).ToHashSet();
        var idsAfterFirst = Catalog.ReadIds(Catalog.WriteIds(ids));
        var reversedIds = Catalog.ReadIds(Catalog.WriteIds(ids));
        var second = Catalog.AssignIds(release2, ids);
        var reversed = Catalog.AssignIds(Enumerable.Reverse(release2).ToArray(), reversedIds);

        Check("Failed stream check", !release1.Any(s => s.Name == "Failed FM"));
        Check("Unchecked station", release1.Any(s => s.Name == "Unchecked FM"));
        Check("Same stream twice in IPRD",
            release1.Count(s => s.Url.Contains("dup.example", StringComparison.OrdinalIgnoreCase)) == 1
            && release1.Any(s => s.Name == "Dup One"));

        var andorra = release1.Single(s => s.Name == "Flaix 93.8");
        var andorraJson = JsonNode.Parse(Catalog.WriteStations([new CatalogStation(Guid.NewGuid(), andorra)]))!["stations"]![0]!.AsObject();
        Check("Station from a country file",
            andorra.Country == "AD" && andorra.Logo is not null && andorra.Genres.SequenceEqual(["Hits", "Pop"])
            && andorraJson.ContainsKey("id") && andorraJson.ContainsKey("logo")
            && !andorraJson.ContainsKey("language") && !andorraJson.ContainsKey("bitrate"));
        Check("Country from a file not named after it", release1.Single(s => s.Name == "Radio France Inter").Country == "FR");
        Check("Ordered by country code", release1.Select(s => s.Country).SequenceEqual(release1.Select(s => s.Country).Order(StringComparer.Ordinal)));

        Check("Unchanged station", IdOf(second, "Flaix 93.8") == first["Flaix 93.8"]);
        Check("Station moves to another URL", IdOf(second, "Mover FM") == first["Mover FM"]);
        Check("Two stations with one name", !firstIds.Contains(IdOf(second, "Twin FM")));
        Check("Two new stations with one name", second.Where(s => s.Station.Name == "Solo FM").All(s => !firstIds.Contains(s.Id)));
        Check("Name match ignores letter case", IdOf(second, "RADIO X") == first["Radio X"]);
        Check("New station",
            !firstIds.Contains(IdOf(second, "Newcomer FM")) && !idsAfterFirst.Values.Any(e => e.Id == IdOf(second, "Newcomer FM")));
        Check("Same input in another order gives the same IDs",
            second.Where(s => firstIds.Contains(s.Id)).OrderBy(s => s.Station.Url).Select(s => (s.Station.Url, s.Id))
                .SequenceEqual(reversed.Where(s => firstIds.Contains(s.Id)).OrderBy(s => s.Station.Url).Select(s => (s.Station.Url, s.Id))));
        Check("A station that left IPRD stays in the map, unlisted",
            ids.Values.Any(e => e.Name == "Twin FM" && !e.Listed) && ids.Values.Count(e => e.Listed) == second.Length);

        var output = Path.Combine(Path.GetTempPath(), $"neradio-catalog-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        try
        {
            var idsPath = Path.Combine(output, "ids.json");
            var stationsPath = Path.Combine(output, "stations.json");
            Check("Input without a stations array fails",
                Catalog.BuildFiles(Path.Combine(fixtures, "no-stations.json"), idsPath, stationsPath) != 0 && !File.Exists(stationsPath));
            Check("Streams without reliability fail",
                Catalog.BuildFiles(Path.Combine(fixtures, "no-reliability.json"), idsPath, stationsPath) != 0 && !File.Exists(stationsPath));
            Check("A build writes a version 1 station list",
                Catalog.BuildFiles(Path.Combine(fixtures, "release1.json"), idsPath, stationsPath) == 0
                && JsonNode.Parse(File.ReadAllText(stationsPath))!["version"]!.GetValue<int>() == 1);
        }
        finally
        {
            Directory.Delete(output, true);
        }

        Console.WriteLine(failures == 0 ? "All tests passed." : $"{failures} test(s) failed.");
        return failures == 0 ? 0 : 1;
    }

    static Guid IdOf(CatalogStation[] catalog, string name) => catalog.Single(s => s.Station.Name == name).Id;

    static void Check(string name, bool passed)
    {
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")}  {name}");
        if (!passed)
        {
            failures++;
        }
    }
}
