using System.Text.Json;
using LinuxOps.Services.Projects;
using Xunit;

namespace LinuxOps.Web.Tests;

/// <summary>Разбор файлов зависимостей и оценка строк вкладки «Проекты» (настольная). Образцы — синтетические, в формате реальных файлов.</summary>
public class ProjectParsersTests
{
    [Fact]
    public void Csproj_VersionsAttributeElementCentralAndDev()
    {
        var central = DepParsers.ParseCentralVersions("""
            <Project><ItemGroup><PackageVersion Include="Serilog" Version="4.1.0" /></ItemGroup></Project>
            """);
        var items = DepParsers.ParseCsproj("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="SSH.NET" Version="2026.0.0" />
                <PackageReference Include="Serilog" />
                <PackageReference Include="Microsoft.EntityFrameworkCore.Design" Version="8.0.31"><PrivateAssets>all</PrivateAssets></PackageReference>
                <PackageReference Include="Exact"><Version>[1.2.3]</Version></PackageReference>
                <PackageReference Include="Ranged" Version="[1.0,2.0)" />
                <PackageReference Include="Prop" Version="$(PropVer)" />
              </ItemGroup>
            </Project>
            """, central);
        Assert.Equal(6, items.Count);
        Assert.Equal("2026.0.0", items[0].Version);
        Assert.Equal("4.1.0", items.Single(i => i.Name == "Serilog").Version);
        Assert.True(items.Single(i => i.Name.EndsWith("Design")).Dev);
        var exact = items.Single(i => i.Name == "Exact");
        Assert.Equal("1.2.3", exact.Version);
        Assert.False(exact.Range);
        var ranged = items.Single(i => i.Name == "Ranged");
        Assert.True(ranged.Range);
        Assert.Equal("1.0", ranged.Version);
        Assert.Equal("", items.Single(i => i.Name == "Prop").Version);
    }

    [Fact]
    public void Requirements_PinnedRangeUnpinnedExtrasMarkersComments()
    {
        var items = DepParsers.ParseRequirements("api/requirements.txt", """
            # комментарий
            uvicorn[standard]==0.54.0
            passlib[bcrypt]==1.7.4  # не поднимать
            Flask_Login>=0.6.3,<1 ; python_version >= "3.8"
            requests
            -r base.txt
            git+https://example.org/x.git
            """);
        Assert.Equal(4, items.Count);
        Assert.Equal(("uvicorn", "0.54.0", false), (items[0].Name, items[0].Version, items[0].Range));
        Assert.Equal("passlib", items[1].Name);
        var fl = items[2];
        Assert.Equal("flask-login", fl.Name);   // PEP 503
        Assert.True(fl.Range);
        Assert.Equal("0.6.3", fl.Version);
        Assert.Equal("", items[3].Version);
        Assert.Contains("не закреплена", items[3].Note);
    }

    [Fact]
    public void Pyproject_ProjectDepsOptionalGroupsAndPoetry()
    {
        var items = DepParsers.ParsePyproject("pyproject.toml", """
            [project]
            name = "app"
            dependencies = [
                "fastapi>=0.115.0",
                "sqlalchemy[asyncio]>=2.0.36",  # драйвер
            ]

            [project.optional-dependencies]
            kerberos = ["gssapi>=1.8.0"]
            dev = [
                "pytest>=8.0.0",
            ]

            [tool.poetry.dependencies]
            python = "^3.11"
            httpx = "^0.28.1"
            ldap3 = { version = "2.9.1", optional = true }
            """);
        Assert.Contains(items, i => i.Name == "fastapi" && i.Version == "0.115.0" && i.Range && !i.Dev);
        Assert.Contains(items, i => i.Name == "sqlalchemy" && i.Version == "2.0.36");
        Assert.Contains(items, i => i.Name == "gssapi" && !i.Dev && i.Where.EndsWith("[kerberos]"));
        Assert.Contains(items, i => i.Name == "pytest" && i.Dev);
        Assert.Contains(items, i => i.Name == "httpx" && i.Version == "0.28.1" && i.Range && i.Spec == "^0.28.1");
        Assert.Contains(items, i => i.Name == "ldap3" && i.Version == "2.9.1" && !i.Range);
        Assert.DoesNotContain(items, i => i.Name == "python");
    }

    [Fact]
    public void PackageLock_V3_DirectNestedDev()
    {
        var items = DepParsers.ParsePackageLock("frontend/package-lock.json", """
            {"name":"f","lockfileVersion":3,"packages":{
              "":{"name":"f","dependencies":{"react":"^18.3.1","@fontsource/inter":"^5.1.1"},"devDependencies":{"vite":"^6.4.0"}},
              "node_modules/react":{"version":"18.3.1"},
              "node_modules/@fontsource/inter":{"version":"5.1.1"},
              "node_modules/vite":{"version":"6.4.6","dev":true},
              "node_modules/vite/node_modules/esbuild":{"version":"0.25.0","dev":true},
              "node_modules/loose-envify":{"version":"1.4.0"},
              "packages/local":{"version":"1.0.0"}
            }}
            """);
        Assert.Equal(5, items.Count);
        Assert.True(items.Single(i => i.Name == "react").Direct);
        Assert.True(items.Single(i => i.Name == "@fontsource/inter").Direct);
        var vite = items.Single(i => i.Name == "vite");
        Assert.True(vite.Direct && vite.Dev);
        var esbuild = items.Single(i => i.Name == "esbuild");
        Assert.False(esbuild.Direct);
        Assert.False(items.Single(i => i.Name == "loose-envify").Direct);
    }

    [Fact]
    public void PackageJson_WithoutLock_LowerBound()
    {
        var items = DepParsers.ParsePackageJson("package.json", """
            {"dependencies":{"express":"^4.21.0","left":"1.2.3","any":"*","git":"github:x/y"},"devDependencies":{"jest":"~29.7"}}
            """);
        Assert.Contains(items, i => i.Name == "express" && i.Version == "4.21.0" && i.Range);
        Assert.Contains(items, i => i.Name == "left" && i.Version == "1.2.3" && !i.Range);
        Assert.Contains(items, i => i.Name == "jest" && i.Version == "29.7.0" && i.Range && i.Dev);
        Assert.Contains(items, i => i.Name == "any" && i.Version == "");
        Assert.Contains(items, i => i.Name == "git" && i.Version == "");
    }

    [Fact]
    public void ParseAll_LockWinsOverManifestInSameFolder()
    {
        var problems = new List<string>();
        var items = DepParsers.ParseAll(new Dictionary<string, string>
        {
            ["web/package.json"] = """{"dependencies":{"react":"^18.0.0"}}""",
            ["web/package-lock.json"] = """{"lockfileVersion":3,"packages":{"":{"dependencies":{"react":"^18.0.0"}},"node_modules/react":{"version":"18.3.1"}}}""",
            ["bad/package-lock.json"] = "{ это не json",
        }, problems);
        Assert.Single(items);
        Assert.Equal("18.3.1", items[0].Version);
        Assert.Single(problems);
        Assert.Contains("bad/package-lock.json", problems[0]);
    }

    [Fact]
    public void Dockerfile_StagesArgsDigestScratch()
    {
        var items = DepParsers.ParseDockerfile("Dockerfile", """
            ARG PY=3.12
            FROM node:24-alpine AS build
            RUN npm ci
            FROM build AS test
            FROM docker.io/library/python:${PY}-slim
            FROM --platform=linux/amd64 nginx:1.30-alpine@sha256:abcdef
            FROM scratch
            """);
        Assert.Equal(3, items.Count);
        Assert.Equal(("node", "24-alpine"), (items[0].Name, items[0].Version));
        Assert.Equal(("python", "3.12-slim"), (items[1].Name, items[1].Version));
        Assert.Equal("nginx", items[2].Name);
        Assert.Contains("digest", items[2].Note);
    }

    [Fact]
    public void Compose_ImagesWithDefaultsAndLatest()
    {
        var items = DepParsers.ParseCompose("docker-compose.yml", """
            services:
              db:
                image: postgres:16-alpine
              dns:
                image: "${DNS_IMAGE:-docker.io/library/nginx:1.30.7-alpine}"
              bot:
                image: localhost/app-bot
            """);
        Assert.Equal(3, items.Count);
        Assert.Equal(("postgres", "16-alpine"), (items[0].Name, items[0].Version));
        Assert.Equal(("nginx", "1.30.7-alpine"), (items[1].Name, items[1].Version));
        Assert.Contains("latest", items[2].Note);
    }

    [Fact]
    public void Manifest_SkipsVendorAndBuildFolders()
    {
        Assert.True(DepParsers.IsManifest("api/requirements-dev.txt"));
        Assert.True(DepParsers.IsManifest("deploy/compose.yaml"));
        Assert.True(DepParsers.IsManifest("Dockerfile.prod"));
        Assert.False(DepParsers.IsManifest("web/node_modules/x/package.json"));
        Assert.False(DepParsers.IsManifest("src/App/obj/project.assets.json"));
        Assert.False(DepParsers.IsManifest("README.md"));
    }

    [Fact]
    public void FixedFor_PicksRangeContainingVersion()
    {
        using var doc = JsonDocument.Parse("""
            {"id":"GHSA-x","affected":[{"package":{"ecosystem":"PyPI","name":"Werkzeug"},"ranges":[{"type":"ECOSYSTEM","events":[
              {"introduced":"0"},{"fixed":"2.3.8"},{"introduced":"3.0.0"},{"fixed":"3.0.6"}]}]}]}
            """);
        Assert.Equal("3.0.6", ProjectCheck.FixedFor(doc.RootElement, new DepItem { Eco = "PyPI", Name = "werkzeug", Version = "3.0.1" }));
        Assert.Equal("2.3.8", ProjectCheck.FixedFor(doc.RootElement, new DepItem { Eco = "PyPI", Name = "werkzeug", Version = "2.0.0" }));
    }

    [Fact]
    public void ParseVuln_SeverityCveAndWithdrawn()
    {
        var item = new DepItem { Eco = "npm", Name = "undici", Version = "7.28.0" };
        var v = ProjectCheck.ParseVuln("""
            {"id":"GHSA-aaaa","aliases":["CVE-2026-1111"],"summary":"Утечка","database_specific":{"severity":"HIGH"},
             "affected":[{"package":{"ecosystem":"npm","name":"undici"},"ranges":[{"type":"SEMVER","events":[{"introduced":"7.0.0"},{"fixed":"7.30.1"}]}]}]}
            """, item, new HashSet<string> { "CVE-2026-1111" });
        Assert.NotNull(v);
        Assert.Equal("CVE-2026-1111", v!.Cve);
        Assert.Equal("7.30.1", v.Fixed);
        Assert.True(v.Kev && v.Serious);
        Assert.Null(ProjectCheck.ParseVuln("""{"id":"GHSA-b","withdrawn":"2026-01-01T00:00:00Z"}""", item, new()));
    }

    [Fact]
    public void ParseVuln_NewestCveIsMain_OldOneRelated()
    {
        // обход исправления 2024 года: в aliases и новая, и старая (уже закрытая) CVE — показывать новую
        var v = ProjectCheck.ParseVuln("""
            {"id":"GHSA-3qf3-8w2g-rqmx","aliases":["CVE-2024-33663","CVE-2026-85394","GHSA-6c5p-j8vq-pqhj","PYSEC-2024-232"],
             "database_specific":{"severity":"CRITICAL"},
             "affected":[{"package":{"ecosystem":"PyPI","name":"python-jose"},"ranges":[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"last_affected":"3.5.0"}]}]}]}
            """, new DepItem { Eco = "PyPI", Name = "python-jose", Version = "3.5.0" }, new());
        Assert.Equal("CVE-2026-85394", v!.Cve);
        Assert.Equal("CVE-2024-33663", v.Also);
        Assert.Equal("", v.Fixed);
        Assert.StartsWith("CVE-2026-85394 (GHSA-3qf3-8w2g-rqmx), связана с CVE-2024-33663", v.Line);
    }

    [Fact]
    public void Grade_VulnsOutdatedPlatformAndRange()
    {
        var vuln = new DepItem { Eco = "PyPI", Name = "gunicorn", Version = "21.2.0", Latest = "27.0.1", FixTo = "22.0.0",
            Vulns = [new DepVuln("GHSA-1", "CVE-2024-6827", "HIGH", 7.5, "", "22.0.0", false)] };
        ProjectCheck.Grade(vuln);
        Assert.Equal("bad", vuln.Severity);
        Assert.Contains("обновить до 22.0.0", vuln.StateText);
        Assert.Contains("устарел: есть 27.0.1", vuln.StateText);

        var platform = new DepItem { Eco = "NuGet", Name = "Microsoft.Extensions.Hosting", Version = "8.0.1", Latest = "11.0.1", LatestSame = "8.0.36" };
        ProjectCheck.Grade(platform);
        Assert.Equal("ok", platform.Severity);
        Assert.True(platform.NextPlatform);
        Assert.Contains("8.0.36", platform.StateText);

        var outdated = new DepItem { Eco = "npm", Name = "react", Version = "18.3.1", Latest = "19.3.1" };
        ProjectCheck.Grade(outdated);
        Assert.Equal("warn", outdated.Severity);

        var zeroMinor = new DepItem { Eco = "PyPI", Name = "fastapi", Version = "0.115.0", Latest = "0.168.1", Range = true, Spec = ">=0.115.0" };
        ProjectCheck.Grade(zeroMinor);
        Assert.Equal("warn", zeroMinor.Severity);
        Assert.Contains("нижней границе", zeroMinor.StateText);
    }

    [Fact]
    public void GradeImage_EolBranchFloatingTagAndDebianBase()
    {
        var cycles = new List<ProjectCheck.Cycle>
        {
            new("26", "26.1.0", new DateTime(2029, 4, 30), true),
            new("20", "20.20.2", new DateTime(2026, 4, 30), true),
        };
        var node = new DepItem { Eco = "Docker", Name = "node", Version = "20-buster-slim" };
        ProjectCheck.GradeImage(node, "node", cycles);
        Assert.Equal("bad", node.Severity);
        Assert.Contains("ветка 20 без поддержки", node.StateText);
        Assert.Contains("Debian 10", node.StateText);

        var redisCycles = new List<ProjectCheck.Cycle> { new("8.2", "8.2.1", null, true), new("7.4", "7.4.12", new DateTime(2029, 12, 1), true), new("7.2", "7.2.9", new DateTime(2026, 2, 1), true) };
        var redis = new DepItem { Eco = "Docker", Name = "redis", Version = "7-alpine" };
        ProjectCheck.GradeImage(redis, "redis", redisCycles);
        Assert.Equal("ok", redis.Severity);
        Assert.Contains("ветка 7.4", redis.StateText);

        var pinned = new DepItem { Eco = "Docker", Name = "node", Version = "26.0.3-alpine" };
        ProjectCheck.GradeImage(pinned, "node", cycles);
        Assert.Equal("warn", pinned.Severity);
        Assert.Equal("26.1.0", pinned.Latest);
    }

    [Fact]
    public void HostScan_ParsesPipDepsAndNpmSections()
    {
        var output = """
            @@LO-PIP
            WARNING: something
            [{"name": "FastAPI", "version": "0.159.1"}, {"name": "pip", "version": "23.3.2"}]

            @@LO-DEPS /app/App.deps.json
            {"libraries":{"App/1.0.0":{"type":"project"},"Serilog/4.1.0":{"type":"package"},"runtimepack.Microsoft.NETCore.App.Runtime.linux-x64/8.0.1":{"type":"runtimepack"}}}
            @@LO-NPM /srv/web/node_modules/.package-lock.json
            {"lockfileVersion":3,"packages":{"node_modules/express":{"version":"4.22.2"}}}
            @@LO-END
            """;
        var (items, note) = ProjectHostScan.Parse(output, "stand · app");
        Assert.Equal("", note);
        Assert.Contains(items, i => i.Eco == "PyPI" && i.Name == "fastapi" && i.Version == "0.159.1" && i.FromHost);
        Assert.Contains(items, i => i.Eco == "NuGet" && i.Name == "Serilog" && i.Version == "4.1.0");
        Assert.DoesNotContain(items, i => i.Name.StartsWith("runtimepack") || i.Name == "App");
        Assert.Contains(items, i => i.Eco == "npm" && i.Name == "express" && i.Where.EndsWith(".package-lock.json"));
    }

    [Fact]
    public void CrossCheck_RangeVulnerableButDeployedClean()
    {
        var repo = new DepItem { Eco = "PyPI", Name = "asyncssh", Version = "2.14.0", Range = true, Spec = ">=2.14.0,<3", Severity = "bad", StateText = "7 уязв.",
            Vulns = [new DepVuln("GHSA-1", "CVE-1", "HIGH", 0, "", "2.24.0", false)] };
        var deployed = new DepItem { Eco = "PyPI", Name = "asyncssh", Version = "2.24.2", FromHost = true, Where = "stand · /opt/netstub" };
        var unpinned = new DepItem { Eco = "PyPI", Name = "pip", Version = "", Severity = "none" };
        var deployedPip = new DepItem { Eco = "PyPI", Name = "pip", Version = "23.3.2", FromHost = true, Where = "stand · /opt/netstub",
            Vulns = [new DepVuln("GHSA-2", "", "HIGH", 0, "", "26.2.0", false)] };
        ProjectCheck.CrossCheck([repo, deployed, unpinned, deployedPip]);
        Assert.Equal("warn", repo.Severity);
        Assert.Contains("stand: 2.24.2 — уязвимостей нет", repo.Note);
        Assert.Equal("bad", unpinned.Severity);
        Assert.Contains("23.3.2 — 1 уязв.", unpinned.Note);
    }

    [Fact]
    public void Report_RoundTripsThroughJson()
    {
        var r = new ProjectReport { Repo = "o/r", Branch = "main", Commit = "abc1234", CheckedAt = new DateTime(2026, 12, 15, 10, 0, 0),
            Items = [new DepItem { Eco = "npm", Name = "x", Version = "1.0.0", Vulns = [new DepVuln("GHSA-1", "", "LOW", 0, "s", "1.0.1", false)] }] };
        var back = JsonSerializer.Deserialize<ProjectReport>(JsonSerializer.Serialize(r))!;
        Assert.Equal("o/r", back.Repo);
        Assert.Single(back.Items[0].Vulns);
        Assert.Equal(1, back.VulnPackages);
    }
}
