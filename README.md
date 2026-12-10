# neradio-catalog

The station catalog of [neradio](https://github.com/gasizdat/neradio), a free, ad-free internet radio app for Windows and Android.

## Where the stations come from

Every station comes from [IPRD](https://github.com/iprd-org/IPRD), the International Public Radio Directory, under the MIT license. A workflow reads IPRD's `catalog.json` each Thursday, the day after IPRD's own weekly build, and builds the catalog from it.

A station that's wrong, missing or no longer plays is fixed at IPRD: report it there, and the next build picks the fix up.

## What's kept

- **Kept:** the stations whose stream passed IPRD's last check, and those IPRD hasn't checked yet.
- **Dropped:**
  - the stations whose stream failed IPRD's check;
  - an entry whose stream URL is the same as an earlier one's, ignoring `http` or `https`, the host's letter case, a default port and a trailing slash.
- **Fields:** each station has its ID, name, stream, logo, genres and country. The country is that of the IPRD folder that lists the station (`streams/de/…` → `DE`). IPRD's language and bitrate aren't kept, as IPRD guesses them.

The catalog is in neradio's station-list format, version 1.

## IDs

Each station has a UUID that stays the same from one release to the next. `ids.json` keeps them:
- a station whose stream URL is unchanged keeps its ID;
- a station whose URL changed keeps its ID when its old URL is gone from IPRD and its name, ignoring letter case, and country match exactly one station that's gone, and no other new station has them;
- any other station gets a new ID.

## The update URL

```
https://github.com/gasizdat/neradio-catalog/releases/latest/download/stations.json.gz
```

A release is published only when the catalog has changed, so its ETag changes only then. Each release names the IPRD commit it was built from.

## Building

The build is a C# file-based app, and needs the .NET 11 SDK or later:

```
dotnet run build/build.cs -- <IPRD catalog.json> ids.json stations.json
dotnet run build/build.cs -- --test
```

The first reads IPRD's catalog and `ids.json`, writes `stations.json` and updates `ids.json`. The second runs the build's tests on the files in `build/fixtures/`.

## License

MIT, with IPRD's copyright notice: see [LICENSE](LICENSE).
