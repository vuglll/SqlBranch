using System.Text;
using System.Text.RegularExpressions;
using SqlBranch.Core.Containers;
using SqlBranch.Core.Engine;
using SqlBranch.Core.Images;

namespace SqlBranch.Core.Tests.Fakes;

/// <summary>
/// Writes the format-2 layout directly (design D2, D3), for tests that need a format-2 pool before
/// <c>pool upgrade</c> exists. After that command exists the same pools can also be built with it.
/// </summary>
internal static partial class Format2Pool
{
    public const string Password = CliWorld.StoredPassword;

    /// <summary>The credentials file of a format-2 pool; <paramref name="state"/> null means no upgrade record.</summary>
    public static string Credentials(string? state = UpgradeRecord.Done, string password = Password) =>
        CredentialsFile.Format2(password, state is null ? null : new UpgradeRecord(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), state)).ToJson();

    /// <summary>Makes the pool of <paramref name="world"/> a format-2 pool.</summary>
    public static void Apply(CliWorld world, string? state = UpgradeRecord.Done) => world.Host.CredentialsJson = Credentials(state);

    public static string VersionId(string name, string stamp = "20261201T090000000Z") => $"{name}@{stamp}";

    /// <summary>The catalog of a name with one version in the legacy files at the top of the image folder.</summary>
    public static string Catalog(string name, string? version) =>
        new ImageCatalogFile(name, version, version is null ? [] : [new ImageVersionRef(version, ".")]).ToJson();

    /// <summary>Metadata files for a fake image pool. Applies only the metadata reads, writes and moves used by publication.</summary>
    internal sealed class ImageFiles
    {
        public Dictionary<string, string> Text { get; } = new(StringComparer.Ordinal);

        public void AddVersion(ImageManifest manifest, string id)
        {
            var name = manifest.Name;
            var path = ImageCatalogFile.Path(name);
            var previous = Text.TryGetValue(path, out var json) ? ImageCatalogFile.TryParse(json)!.Versions : [];
            var directory = previous.Count == 0 ? "." : $"versions/{id}";
            Text[ManifestPath(name, directory)] = manifest.ToJson();
            Text[path] = new ImageCatalogFile(name, id, [.. previous, new ImageVersionRef(id, directory)]).ToJson();
            Text[ImageVersions.IdFile(name)] = id;
        }

        public ContainerResult? Apply(string script)
        {
            if (script is ImageCatalog.ListingScript or ImageCatalog.ListingWithBranchBatchScript)
            {
                var lines = from file in Text
                            let path = file.Key.Split('/')
                            where path.Length >= 5 && path[2] == "images" && !path[3].StartsWith('.')
                            let encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(file.Value))
                            select path switch
                            {
                                [_, _, _, var name, "catalog.json"] => $"SQLBRANCH_CATALOG|{name}|{encoded}",
                                [_, _, _, var name, "manifest.json"] => $"SQLBRANCH_IMAGE|{name}|{encoded}",
                                [_, _, _, var name, "versions", var id, "manifest.json"] => $"SQLBRANCH_VMANIFEST|{name}|versions/{id}|{encoded}",
                                _ => "",
                            };
                return FakeContainerRuntime.Ok(string.Join('\n', lines));
            }

            var build = BuildFolder().Match(script);
            if (build.Success)
            {
                Text[build.Groups["path"].Value] = "";
                return FakeContainerRuntime.Ok();
            }

            var read = Read().Match(script);
            if (read.Success)
            {
                var tag = read.Groups["tag"].Value;
                var path = read.Groups["path"].Value.Replace("/./", "/", StringComparison.Ordinal);
                var value = Text.TryGetValue(path, out var content)
                    ? tag == "LASTID" ? content : Convert.ToBase64String(Encoding.UTF8.GetBytes(content))
                    : "none";
                if (value == "none" && script.Contains("SQLBRANCH_CATALOGFILE=legacy", StringComparison.Ordinal) &&
                    Text.ContainsKey(path[..path.LastIndexOf('/')] + "/manifest.json"))
                {
                    value = "legacy";
                }

                return FakeContainerRuntime.Ok($"SQLBRANCH_{tag}={value}");
            }

            var write = Write().Match(script);
            if (write.Success)
            {
                var path = write.Groups["path"].Value;
                Text[path] = Encoding.UTF8.GetString(Convert.FromBase64String(write.Groups["value"].Value));
                return FakeContainerRuntime.Ok();
            }

            var id = WriteId().Match(script);
            if (id.Success)
            {
                Text[id.Groups["path"].Value] = id.Groups["id"].Value;
                return FakeContainerRuntime.Ok();
            }

            var list = List().Match(script);
            if (list.Success)
            {
                var folder = list.Groups["dir"].Value + "/";
                return FakeContainerRuntime.Ok(string.Join('\n', Text.Keys.Where(p => p.StartsWith(folder, StringComparison.Ordinal))
                    .Select(p => p[folder.Length..].Split('/')[0]).Distinct(StringComparer.Ordinal)));
            }

            var remove = Remove().Match(script);
            if (remove.Success)
            {
                var path = remove.Groups["path"].Value;
                foreach (var key in Text.Keys.Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal)).ToArray())
                {
                    Text.Remove(key);
                }

                return FakeContainerRuntime.Ok();
            }

            var move = Move().Match(script);
            if (!move.Success)
            {
                return null;
            }

            var source = move.Groups["from"].Value + "/";
            var target = move.Groups["to"].Value + "/";
            if (script.Contains("test ! -e", StringComparison.Ordinal) && Text.Keys.Any(p => p.StartsWith(target, StringComparison.Ordinal)))
            {
                return FakeContainerRuntime.Fail(1, "test: target exists");
            }

            Assert.True(Text.ContainsKey(source + "manifest.json"), "The sealed folder must have a manifest before it moves.");
            foreach (var path in Text.Keys.Where(p => p.StartsWith(source, StringComparison.Ordinal)).ToArray())
            {
                Text.Add(target + path[source.Length..], Text[path]);
                Text.Remove(path);
            }
            return FakeContainerRuntime.Ok();
        }

        private static string ManifestPath(string name, string directory) =>
            directory == "." ? ImagePaths.Manifest(name) : $"{ImagePaths.Image(name)}/{directory}/manifest.json";

        public ContainerResult AppendStatusFiles(ContainerResult result)
        {
            var lines = Text.Keys.Select(key => key.Split('/')).Select(path => path switch
            {
                ["", "pool", "build", var id] => $"SQLBRANCH_BUILD|{id}",
                ["", "pool", "images", var name, "manifest.json"] => $"SQLBRANCH_IMAGE|{name}",
                ["", "pool", "images", var name, "catalog.json.new"] => $"SQLBRANCH_UPGRADETEMP|/pool/images/{name}/catalog.json.new",
                ["", "pool", "images", var name, "versions", var id, ..] => $"SQLBRANCH_VERSIONDIR|{name}|{id}",
                _ => "",
            }).Distinct(StringComparer.Ordinal);
            return result with { StdOut = result.StdOut + "\n" + string.Join('\n', lines) };
        }
    }

    [GeneratedRegex(@"^mkdir -p '/pool/build' && mkdir '(?<path>/pool/build/[^']+)'")]
    private static partial Regex BuildFolder();

    [GeneratedRegex(@"if \[ -f '(?<path>/pool/[^']+)' \]; then echo SQLBRANCH_(?<tag>LASTID|CATALOGFILE|MANIFEST)=")]
    private static partial Regex Read();

    [GeneratedRegex(@"printf %s '(?<value>[A-Za-z0-9+/=]+)' \| base64 -d > '(?<path>/pool/[^']+/(?:manifest|catalog)\.json)(?:\.new)?'")]
    private static partial Regex Write();

    [GeneratedRegex(@"printf %s '(?<id>[^']+)' > '(?<path>/pool/images/\.ids/[^']+)\.new'")]
    private static partial Regex WriteId();

    [GeneratedRegex(@"^ls -1A '(?<dir>/pool/images/[^']+/versions)' 2>/dev/null \|\| true$")]
    private static partial Regex List();

    [GeneratedRegex(@"^rm -(?:rf|f) '(?<path>/pool/(?:images|build)/[^']+)'$")]
    private static partial Regex Remove();

    [GeneratedRegex(@"mv -T '(?<from>/pool/build/[^']+/sealed)' '(?<to>/pool/images/[^']+)'")]
    private static partial Regex Move();
}
