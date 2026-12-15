using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using VRCVideoCacher.Services.JsRuntime;
using VRCVideoCacher.Services.YouTube;

namespace VRCVideoCacher.Tests;

public class YouTubeJsRuntimeTests
{
    [Fact]
    public async Task ExplicitRuntimeOverrideWinsOverDiscovery()
    {
        using var folder = new TempFolder();
        var explicitPath = await folder.WriteFileAsync(ExeName("custom-runtime"), "x");
        var bundledDeno = await folder.WriteFileAsync(ExeName("deno"), "x");
        var node = await folder.WriteFileAsync(ExeName("node"), "x");
        var pathDir = Path.GetDirectoryName(node)!;

        var found = await JsRuntimeLocator.FindAsync(new()
        {
            ExplicitPath = explicitPath,
            ExplicitKind = JsRuntimeKind.Bun,
            BundledDenoPath = bundledDeno,
            PathDirectories = [pathDir]
        });

        Assert.NotNull(found);
        Assert.Equal(JsRuntimeKind.Bun, found!.Kind);
        Assert.Equal(explicitPath, found.Path);
    }

    [Fact]
    public async Task DiscoveryPrefersBundledDenoThenNodeThenBun()
    {
        using var folder = new TempFolder();
        var bundledDeno = await folder.WriteFileAsync(ExeName("deno"), "x");
        var nodeDir = Path.Combine(folder.Path, "node-path");
        Directory.CreateDirectory(nodeDir);
        var node = await folder.WriteFileAsync(Path.Join("node-path", ExeName("node")), "x");
        var bun = await folder.WriteFileAsync(Path.Join("node-path", ExeName("bun")), "x");

        var withDeno = await JsRuntimeLocator.FindAsync(new()
        {
            BundledDenoPath = bundledDeno,
            PathDirectories = [nodeDir]
        });
        Assert.Equal(JsRuntimeKind.Deno, withDeno?.Kind);
        Assert.Equal(bundledDeno, withDeno?.Path);

        var withNode = await JsRuntimeLocator.FindAsync(new()
        {
            BundledDenoPath = Path.Combine(folder.Path, "missing-deno"),
            PathDirectories = [nodeDir]
        });
        Assert.Equal(JsRuntimeKind.Node, withNode?.Kind);
        Assert.Equal(node, withNode?.Path);

        File.Delete(node);
        var withBun = await JsRuntimeLocator.FindAsync(new()
        {
            BundledDenoPath = Path.Combine(folder.Path, "missing-deno"),
            PathDirectories = [nodeDir]
        });
        Assert.Equal(JsRuntimeKind.Bun, withBun?.Kind);
        Assert.Equal(bun, withBun?.Path);

        var embedded = await JsRuntimeLocator.FindAsync(new()
        {
            BundledDenoPath = Path.Combine(folder.Path, "missing-deno"),
            PathDirectories = [Path.Combine(folder.Path, "empty")]
        });
        Assert.Equal(JsRuntimeKind.Embedded, embedded?.Kind);
        Assert.Equal("embedded", embedded?.Path);
    }

    [Fact]
    public async Task PreferredRuntimeWinsOverDiscoveryOrderAndFallsBackWhenMissing()
    {
        using var folder = new TempFolder();
        var bundledDeno = await folder.WriteFileAsync(ExeName("deno"), "x");
        var bin = Path.Combine(folder.Path, "bin");
        Directory.CreateDirectory(bin);
        var node = await folder.WriteFileAsync(Path.Join("bin", ExeName("node")), "x");
        var bun = await folder.WriteFileAsync(Path.Join("bin", ExeName("bun")), "x");

        var withBun = await JsRuntimeLocator.FindAsync(new()
        {
            Preferred = JsRuntimeKind.Bun,
            BundledDenoPath = bundledDeno,
            PathDirectories = [bin]
        });
        Assert.Equal(JsRuntimeKind.Bun, withBun?.Kind);
        Assert.Equal(bun, withBun?.Path);

        var withNode = await JsRuntimeLocator.FindAsync(new()
        {
            Preferred = JsRuntimeKind.Node,
            BundledDenoPath = bundledDeno,
            PathDirectories = [bin]
        });
        Assert.Equal(JsRuntimeKind.Node, withNode?.Kind);
        Assert.Equal(node, withNode?.Path);

        var withDeno = await JsRuntimeLocator.FindAsync(new()
        {
            Preferred = JsRuntimeKind.Deno,
            BundledDenoPath = bundledDeno,
            PathDirectories = [bin]
        });
        Assert.Equal(JsRuntimeKind.Deno, withDeno?.Kind);
        Assert.Equal(bundledDeno, withDeno?.Path);

        var missingPreferred = await JsRuntimeLocator.FindAsync(new()
        {
            Preferred = JsRuntimeKind.Bun,
            BundledDenoPath = bundledDeno,
            PathDirectories = [Path.Combine(folder.Path, "empty")]
        });
        Assert.Equal(JsRuntimeKind.Deno, missingPreferred?.Kind);
        Assert.Equal(bundledDeno, missingPreferred?.Path);

        var withEmbedded = await JsRuntimeLocator.FindAsync(new()
        {
            Preferred = JsRuntimeKind.Embedded,
            BundledDenoPath = bundledDeno,
            PathDirectories = [bin]
        });
        Assert.Equal(JsRuntimeKind.Embedded, withEmbedded?.Kind);
        Assert.Equal("embedded", withEmbedded?.Path);

        Assert.Equal(JsRuntimeKind.Bun, JsRuntimeLocator.ParseKind("bun"));
        Assert.Equal(JsRuntimeKind.Deno, JsRuntimeLocator.ParseKind(" Deno "));
        Assert.Equal(JsRuntimeKind.Node, JsRuntimeLocator.ParseKind("node"));
        Assert.Equal(JsRuntimeKind.Embedded, JsRuntimeLocator.ParseKind("jint"));
        Assert.Equal(JsRuntimeKind.Embedded, JsRuntimeLocator.ParseKind("embedded"));
        Assert.Null(JsRuntimeLocator.ParseKind("unknown"));
    }

    [Fact]
    public async Task ManagedPathsWinOverPathAndFallbackUsesManagedRuntime()
    {
        using var folder = new TempFolder();
        var missingDeno = Path.Combine(folder.Path, "missing-deno");
        var managedNode = await folder.WriteFileAsync(Path.Join("utils", ExeName("node")), "x");
        var managedBun = await folder.WriteFileAsync(Path.Join("utils", ExeName("bun")), "x");
        var bin = Path.Combine(folder.Path, "bin");
        Directory.CreateDirectory(bin);
        await folder.WriteFileAsync(Path.Join("bin", ExeName("node")), "x");
        await folder.WriteFileAsync(Path.Join("bin", ExeName("bun")), "x");

        var node = await JsRuntimeLocator.FindAsync(new()
        {
            Preferred = JsRuntimeKind.Node,
            BundledDenoPath = missingDeno,
            ManagedNodePath = managedNode,
            ManagedBunPath = managedBun,
            PathDirectories = [bin]
        });
        Assert.Equal(JsRuntimeKind.Node, node?.Kind);
        Assert.Equal(managedNode, node?.Path);

        var discovered = await JsRuntimeLocator.FindAsync(new()
        {
            BundledDenoPath = missingDeno,
            ManagedNodePath = managedNode,
            ManagedBunPath = managedBun,
            PathDirectories = [bin]
        });
        Assert.Equal(JsRuntimeKind.Node, discovered?.Kind);
        Assert.Equal(managedNode, discovered?.Path);

        var fallbackToBun = await JsRuntimeLocator.FindAsync(new()
        {
            Preferred = JsRuntimeKind.Node,
            BundledDenoPath = missingDeno,
            ManagedNodePath = Path.Combine(folder.Path, "missing-node"),
            ManagedBunPath = managedBun,
            PathDirectories = [Path.Combine(folder.Path, "empty")]
        });
        Assert.Equal(JsRuntimeKind.Bun, fallbackToBun?.Kind);
        Assert.Equal(managedBun, fallbackToBun?.Path);
    }

    [Fact]
    public void SelectsLatestLtsNodeVersionAndBuildsAssetUrls()
    {
        var json = """
                   [
                     { "version": "v24.1.0", "lts": false },
                     { "version": "v22.11.0", "lts": "Jod" },
                     { "version": "v20.18.0", "lts": "Iron" }
                   ]
                   """;
        Assert.Equal("v22.11.0", JsRuntimeAssets.SelectLatestNodeVersion(json));

        var noLts = """[{ "version": "v24.1.0", "lts": false }, { "version": "v23.0.0", "lts": false }]""";
        Assert.Equal("v24.1.0", JsRuntimeAssets.SelectLatestNodeVersion(noLts));
        Assert.Null(JsRuntimeAssets.SelectLatestNodeVersion("not json"));

        Assert.Equal("node-v22.11.0-win-x64.zip",
            JsRuntimeAssets.NodeAssetName("v22.11.0", true, Architecture.X64));
        Assert.Equal("node-v22.11.0-linux-arm64.tar.xz",
            JsRuntimeAssets.NodeAssetName("22.11.0", false, Architecture.Arm64));
        Assert.Null(JsRuntimeAssets.NodeAssetName("v22.11.0", true, Architecture.X86));
        Assert.Equal("https://nodejs.org/dist/v22.11.0/node-v22.11.0-win-x64.zip",
            JsRuntimeAssets.NodeDownloadUrl("22.11.0", "node-v22.11.0-win-x64.zip"));

        Assert.Equal("bun-windows-x64.zip", JsRuntimeAssets.BunAssetName(true, Architecture.X64));
        Assert.Equal("bun-linux-arm64.zip", JsRuntimeAssets.BunAssetName(false, Architecture.Arm64));
        Assert.Null(JsRuntimeAssets.BunAssetName(false, Architecture.X86));
        Assert.Equal("https://github.com/oven-sh/bun/releases/latest/download/bun-linux-x64.zip",
            JsRuntimeAssets.BunDownloadUrl("bun-linux-x64.zip"));

        Assert.Equal(JsRuntimeKind.Node, JsRuntimeLocator.ConfiguredKind(null));
        Assert.Equal(JsRuntimeKind.Node, JsRuntimeLocator.ConfiguredKind("unknown"));
        Assert.Equal(JsRuntimeKind.Bun, JsRuntimeLocator.ConfiguredKind(" bun "));
        Assert.Equal(JsRuntimeKind.Embedded, JsRuntimeLocator.ConfiguredKind("jint"));
    }

    [Fact]
    public async Task UsesPathEnvironmentWhenNoDirectoriesSupplied()
    {
        using var folder = new TempFolder();
        var bin = Path.Combine(folder.Path, "bin");
        Directory.CreateDirectory(bin);
        var bun = await folder.WriteFileAsync(Path.Join("bin", ExeName("bun")), "x");

        var found = await JsRuntimeLocator.FindAsync(new()
        {
            BundledDenoPath = null,
            PathEnvironment = bin
        });

        Assert.Equal(JsRuntimeKind.Bun, found?.Kind);
        Assert.Equal(bun, found?.Path);
    }

    [Fact]
    public void BuildsCorrectCliPerRuntime()
    {
        var script = Path.Join(Path.GetTempPath(), "vvc-test", "solver.mjs");

        var deno = JsRuntimeCommandLine.CreateStartInfo(new(JsRuntimeKind.Deno, "deno"), new()
        {
            ScriptPath = script,
            RuntimeFlags = ["--allow-env"],
            Arguments = ["-p", "4416"]
        });
        Assert.Equal("deno", deno.FileName);
        var denoArgs = deno.ArgumentList.ToList();
        Assert.Equal("run", denoArgs[0]);
        Assert.Contains("--no-config", denoArgs);
        Assert.Contains("--no-lock", denoArgs);
        Assert.Contains("--quiet", denoArgs);
        Assert.Contains("--allow-env", denoArgs);
        Assert.True(denoArgs.IndexOf("--allow-env") < denoArgs.IndexOf(script));
        Assert.Equal(script, denoArgs[denoArgs.IndexOf(script)]);
        Assert.Equal(["-p", "4416"], denoArgs.Skip(denoArgs.IndexOf(script) + 1));
        Assert.True(deno.RedirectStandardInput);
        Assert.True(deno.RedirectStandardOutput);
        Assert.True(deno.RedirectStandardError);
        Assert.Equal(Path.GetDirectoryName(script), deno.WorkingDirectory);

        var node = JsRuntimeCommandLine.CreateStartInfo(new(JsRuntimeKind.Node, "node"), new() { ScriptPath = script });
        var nodeArgs = node.ArgumentList.ToList();
        Assert.Equal("--no-warnings", nodeArgs[0]);
        Assert.Equal(script, nodeArgs[1]);

        var bun = JsRuntimeCommandLine.CreateStartInfo(new(JsRuntimeKind.Bun, "bun"), new() { ScriptPath = script });
        var bunArgs = bun.ArgumentList.ToList();
        Assert.Equal("run", bunArgs[0]);
        Assert.Equal(script, bunArgs[1]);
    }

    [Fact]
    public async Task EmbeddedRuntimeExecutesModuleInProcessAndCapturesOutput()
    {
        using var folder = new TempFolder();
        var scriptPath = await folder.WriteFileAsync("solver.mjs",
            "const input = JSON.parse(globalThis.__JSC_INPUT__);\n" +
            "globalThis.__JSC_EMIT__(JSON.stringify({ type: \"result\", value: input.value }));\n");
        var runtime = new JintJsRuntime();

        var result = await runtime.RunAsync(new()
        {
            ScriptPath = scriptPath,
            Stdin = """{"value":"in-process"}""",
            WorkingDirectory = folder.Path,
            Timeout = TimeSpan.FromSeconds(5)
        });

        Assert.True(result.Success);
        Assert.Contains("in-process", result.StandardOutput);
        Assert.Equal(JsRuntimeKind.Embedded, runtime.Info.Kind);
        Assert.Throws<NotSupportedException>(() => runtime.CreateStartInfo(new() { ScriptPath = scriptPath }));
    }

    [Fact]
    public async Task SolverWritesRuntimeAgnosticModulesAndRunsViaInjectedRuntime()
    {
        var runtime = new FakeJsRuntime();
        var solver = new YouTubeJsChallengeSolver(runtime);

        var requests = new List<YouTubeJsRequest>
        {
            new("n", ["challenge-one"]),
            new("sig", [YouTubeUrlHelpers.BuildSignatureChallenge(4)])
        };
        var result = await solver.SolveAsync("player-js-code", requests);

        Assert.True(result.Success);
        Assert.Equal(2, result.Responses.Count);
        Assert.True(result.Responses.All(r => r.Success));
        Assert.Equal("N:challenge-one", result.Responses[0].Data?["challenge-one"]);
        Assert.Equal("SIG", result.Responses[1].Data?[requests[1].Challenges[0]]);

        Assert.NotNull(runtime.LastRequest);
        Assert.NotNull(runtime.ScriptContent);
        Assert.NotNull(runtime.LibContent);
        Assert.NotNull(runtime.MeriyahContent);
        Assert.NotNull(runtime.AstringContent);
        Assert.Contains("import { lib } from \"./lib.mjs\"", runtime.ScriptContent);
        Assert.Contains("var jsc", runtime.ScriptContent);
        Assert.DoesNotContain("//__YT_SOLVER_CORE__", runtime.ScriptContent);
        Assert.Contains("jsc.default(JSON.parse(input))", runtime.ScriptContent);
        Assert.DoesNotContain("npm:", runtime.ScriptContent);
        Assert.DoesNotContain("npm:", runtime.LibContent);
        Assert.Contains("./meriyah.mjs", runtime.LibContent);
        Assert.Contains("./astring.mjs", runtime.LibContent);
        Assert.Contains("export { parse", runtime.MeriyahContent);
        Assert.Contains("export function generate", runtime.AstringContent);

        var payload = JObject.Parse(runtime.LastRequest!.Stdin!);
        Assert.Equal("player", payload["type"]?.Value<string>());
        Assert.Equal("player-js-code", payload["player"]?.Value<string>());
        Assert.True(payload["output_preprocessed"]?.Value<bool>());
        var payloadRequests = Assert.IsType<JArray>(payload["requests"]);
        Assert.Equal("n", payloadRequests[0]["type"]?.Value<string>());
        Assert.Equal("challenge-one", payloadRequests[0]["challenges"]?[0]?.Value<string>());
        Assert.Equal("sig", payloadRequests[1]["type"]?.Value<string>());
        Assert.Equal(requests[1].Challenges[0], payloadRequests[1]["challenges"]?[0]?.Value<string>());
        Assert.False(Directory.Exists(Path.GetDirectoryName(runtime.LastRequest.ScriptPath)));
    }

    [Fact]
    public async Task SolverReportsRuntimeFailureWithoutThrowing()
    {
        var runtime = new FakeJsRuntime
        {
            Result = new JsRunResult(1, string.Empty, "deno exploded")
        };
        var solver = new YouTubeJsChallengeSolver(runtime);

        var result = await solver.SolveAsync("player", [new("n", ["x"])]);

        Assert.False(result.Success);
        Assert.Contains("deno exploded", result.Error);
        Assert.Empty(result.Responses);
    }

    [Fact]
    public async Task SolverReportsInvalidOutputWithoutThrowing()
    {
        var runtime = new FakeJsRuntime
        {
            Result = new JsRunResult(0, "not json", string.Empty)
        };
        var solver = new YouTubeJsChallengeSolver(runtime);

        var result = await solver.SolveAsync("player", [new("n", ["x"])]);

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public void ChallengeCollectorFindsNQueriesManifestPathsAndSignatureLengths()
    {
        var challenges = YouTubeChallengeCollector.Collect(JObject.Parse(YouTubeTestFixtures.PlayerResponseJson));

        Assert.Contains("formatN", challenges.NChallenges);
        Assert.Contains("adaptiveN", challenges.NChallenges);
        Assert.Contains("sabrN", challenges.NChallenges);
        Assert.Contains("manifestN", challenges.NChallenges);
        Assert.Contains("dashN", challenges.NChallenges);
        Assert.Contains("sigN", challenges.NChallenges);
        Assert.Equal([6], challenges.SignatureLengths);
    }

    [Fact]
    public async Task NetscapeCookieProviderFiltersByDomainPathAndExpiry()
    {
        using var folder = new TempFolder();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var content = string.Join('\n',
            "# Netscape HTTP Cookie File",
            $".youtube.com\tTRUE\t/\tFALSE\t0\tSID\tvalid",
            $"#HttpOnly_.youtube.com\tTRUE\t/\tFALSE\t{now + 3600}\tPREF\tpref",
            $".youtube.com\tTRUE\t/\tFALSE\t{now - 3600}\tOLD\texpired",
            ".other.com\tTRUE\t/\tFALSE\t0\tOTHER\tno",
            "");
        var path = await folder.WriteFileAsync("cookies.txt", content);
        var provider = new NetscapeCookieJarCookieProvider(path);

        var header = await provider.GetCookieHeaderAsync(new Uri("https://www.youtube.com/watch?v=abc"));

        Assert.Equal("SID=valid; PREF=pref", header);
        Assert.Null(await provider.GetCookieHeaderAsync(new Uri("https://example.com/")));
    }

    [Fact]
    public async Task BgUtilHttpPotProviderPostsGetPotRequest()
    {
        var handler = new FakeHttpHandler((_, body, _) =>
        {
            var json = JObject.Parse(body!);
            Assert.Equal("binding-1", json["content_binding"]?.Value<string>());
            Assert.Equal("WEB", json["innertube_context"]?["client"]?["clientName"]?.Value<string>());
            Assert.Equal("CgtVisitor", json["innertube_context"]?["client"]?["visitorData"]?.Value<string>());
            return Task.FromResult(FakeHttpHandler.Json(
                """{"contentBinding":"binding-1","poToken":"BGUT_TOKEN","expiresAt":"2027-01-01T00:00:00Z"}"""));
        });
        var provider = new BgUtilHttpPotProvider(new HttpClient(handler), "http://localhost:4416/");

        var result = await provider.GetPoTokenAsync(new("binding-1", "vid", "WEB", "2.20260101.00.00", "CgtVisitor"));

        Assert.NotNull(result);
        Assert.Equal("BGUT_TOKEN", result!.PoToken);
        Assert.Equal("binding-1", result.ContentBinding);
        Assert.Equal(DateTimeOffset.Parse("2027-01-01T00:00:00Z").ToUnixTimeSeconds(),
            result.ExpiresAt!.Value.ToUnixTimeSeconds());
        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("http://localhost:4416/get_pot", request.Url);
    }

    [Fact]
    public async Task BgUtilHttpPotProviderReturnsNullOnError()
    {
        var handler = new FakeHttpHandler((_, _, _) =>
            Task.FromResult(FakeHttpHandler.Json("""{"error":"no token for you"}""")));
        var provider = new BgUtilHttpPotProvider(new HttpClient(handler), "http://localhost:4416");

        var result = await provider.GetPoTokenAsync(new("binding", "vid", "WEB", "1", null));

        Assert.Null(result);
    }

    private static string ExeName(string baseName) =>
        OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Join(System.IO.Path.GetTempPath(),
            $"vvc-yt-tests-{Guid.NewGuid():N}");

        public TempFolder() => Directory.CreateDirectory(Path);

        public async Task<string> WriteFileAsync(string relativePath, string content)
        {
            var fullPath = System.IO.Path.Join(Path, relativePath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
            await File.WriteAllTextAsync(fullPath, content);
            return fullPath;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, true);
            }
            catch (IOException)
            {
                // Disposable temp folder.
            }
        }
    }

    private sealed class FakeJsRuntime : IJsRuntime
    {
        public JsRuntimeInfo Info { get; } = new(JsRuntimeKind.Node, "fake-node");
        public JsRunRequest? LastRequest { get; private set; }
        public string? ScriptContent { get; private set; }
        public string? LibContent { get; private set; }
        public string? MeriyahContent { get; private set; }
        public string? AstringContent { get; private set; }
        public JsRunResult? Result { get; init; }

        public ProcessStartInfo CreateStartInfo(JsRunRequest request) =>
            throw new NotSupportedException();

        public async Task<JsRunResult> RunAsync(JsRunRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            var directory = Path.GetDirectoryName(request.ScriptPath)!;
            ScriptContent = await File.ReadAllTextAsync(request.ScriptPath, ct);
            LibContent = await File.ReadAllTextAsync(Path.Join(directory, "lib.mjs"), ct);
            MeriyahContent = await File.ReadAllTextAsync(Path.Join(directory, "meriyah.mjs"), ct);
            AstringContent = await File.ReadAllTextAsync(Path.Join(directory, "astring.mjs"), ct);
            if (Result is not null)
                return Result;

            var payload = JObject.Parse(request.Stdin!);
            var responses = new JArray();
            foreach (var requestJson in (JArray)payload["requests"]!)
            {
                var type = requestJson["type"]?.Value<string>();
                var data = new JObject();
                foreach (var challenge in (JArray)requestJson["challenges"]!)
                {
                    var value = challenge.Value<string>()!;
                    data[value] = type == "sig" ? "SIG" : $"N:{value}";
                }

                responses.Add(new JObject { ["type"] = "result", ["data"] = data });
            }

            var output = new JObject { ["type"] = "result", ["responses"] = responses };
            return new(0, output.ToString(Newtonsoft.Json.Formatting.None), string.Empty);
        }
    }
}
