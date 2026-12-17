using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Forum.Worker.Native;
using Forum.Worker.Staging;
using Forum.Worker.Verifier;

namespace Forum.Worker.Tests;

/// <summary>Path validation, staging, manifest and DACL shape. No process is launched here.</summary>
public sealed class StagingTests(NativeEnvironment environment)
{
    [Theory]
    [InlineData("a.txt", null)]
    [InlineData("dir/sub/file.cs", null)]
    [InlineData("", "PATH_EMPTY")]
    [InlineData("/rooted.txt", "PATH_NOT_RELATIVE")]
    [InlineData(@"dir\file.txt", "PATH_NOT_RELATIVE")]
    [InlineData(@"\\server\share\x", "PATH_NOT_RELATIVE")]
    [InlineData("C:/Windows/win.ini", "PATH_STREAM_OR_DRIVE")]
    [InlineData("file.txt:stream", "PATH_STREAM_OR_DRIVE")]
    [InlineData("a/../b.txt", "PATH_SEGMENT_INVALID")]
    [InlineData("./a.txt", "PATH_SEGMENT_INVALID")]
    [InlineData("a//b.txt", "PATH_SEGMENT_INVALID")]
    [InlineData("trailing.", "PATH_TRAILING_DOT_OR_SPACE")]
    [InlineData("trailing ", "PATH_TRAILING_DOT_OR_SPACE")]
    [InlineData("NUL", "PATH_RESERVED_NAME")]
    [InlineData("dir/con.txt", "PATH_RESERVED_NAME")]
    [InlineData("COM1.log", "PATH_RESERVED_NAME")]
    [InlineData("PROGRA~1/x.txt", "PATH_SHORT_NAME_ALIAS")]
    [InlineData("wild*.txt", "PATH_CHARACTER_INVALID")]
    [InlineData("tab\tname", "PATH_CHARACTER_INVALID")]
    public void PathsAreValidatedBeforeAnyByteIsWritten(string path, string? expected) =>
        Assert.Equal(expected, StagedPath.Reject(path));

    [Fact]
    public void CaseAliasesAndFileDirectoryOverlapsCollide()
    {
        Assert.Equal(["A/B.TXT"], StagedPath.Collisions(["a/b.txt", "A/B.TXT"]));
        Assert.Equal(["a/b"], StagedPath.Collisions(["a", "a/b"]));
        Assert.Empty(StagedPath.Collisions(["a/b", "a/c"]));
    }

    [Fact]
    public void StagingWritesExactBytesAndRecordsAProtectedAttemptOnlyDacl()
    {
        using var identity = AppContainerIdentity.Create(NativeEnvironment.NewAttemptId(), true, []);
        var workspace = AttemptWorkspace.Create(environment.ControlledRoot, identity.Name["forum.attempt.".Length..], identity.Sid, OfflineBuildRecipe.Areas);
        try
        {
            var manifest = workspace.Stage([File("src", "deep/nested/a.cs", "class A {}"), File("tools", "feed/x.nupkg", "zip")]);

            Assert.Equal("class A {}", System.IO.File.ReadAllText(Path.Join(workspace.AreaPath("src"), @"deep\nested\a.cs")));
            Assert.Equal(2, manifest.Entries.Length);
            Assert.StartsWith("sha256:", manifest.Digest, StringComparison.Ordinal);

            // Protected (no inherited parent ACEs), owner and SYSTEM, and exactly the attempt grant.
            Assert.StartsWith("D:P", manifest.AreaSddl["src"], StringComparison.Ordinal);
            Assert.Contains(";;;ATTEMPT)", manifest.AreaSddl["src"], StringComparison.Ordinal);
            Assert.Contains("(A;OICI;0x1200a9;;;ATTEMPT)", manifest.AreaSddl["tools"], StringComparison.Ordinal);
            Assert.DoesNotContain(identity.Sid.Value, Sddl(workspace.Root), StringComparison.Ordinal);
            Assert.DoesNotContain(";;;AC)", string.Concat(manifest.AreaSddl.Values), StringComparison.Ordinal);
            Assert.DoesNotContain(";;;BU)", string.Concat(manifest.AreaSddl.Values), StringComparison.Ordinal);
            Assert.DoesNotContain(";;;WD)", string.Concat(manifest.AreaSddl.Values), StringComparison.Ordinal);
        }
        finally
        {
            Assert.True(workspace.Cleanup().Removed);
        }
    }

    [Fact]
    public void TheManifestDigestDependsOnlyOnStagedContent()
    {
        string Digest()
        {
            using var identity = AppContainerIdentity.Create(NativeEnvironment.NewAttemptId(), true, []);
            var workspace = AttemptWorkspace.Create(environment.ControlledRoot, identity.Name["forum.attempt.".Length..], identity.Sid, OfflineBuildRecipe.Areas);
            try
            {
                return workspace.Stage([File("src", "b.txt", "two"), File("src", "a.txt", "one")]).Digest;
            }
            finally
            {
                workspace.Cleanup();
            }
        }

        Assert.Equal(Digest(), Digest());
    }

    [Theory]
    [InlineData("DIGEST_MISMATCH")]
    [InlineData("PATH_COLLISION")]
    [InlineData("AREA_UNKNOWN")]
    [InlineData("PATH_SEGMENT_INVALID")]
    public void InvalidStagingIsRejectedWithAStableCode(string code)
    {
        using var identity = AppContainerIdentity.Create(NativeEnvironment.NewAttemptId(), true, []);
        var workspace = AttemptWorkspace.Create(environment.ControlledRoot, identity.Name["forum.attempt.".Length..], identity.Sid, OfflineBuildRecipe.Areas);
        StagedFile[] files = code switch
        {
            "DIGEST_MISMATCH" => [File("src", "a.txt", "real") with { Digest = AttemptWorkspace.Digest("other"u8) }],
            "PATH_COLLISION" => [File("src", "Dir/a.txt", "1"), File("src", "dir/A.txt", "2")],
            "AREA_UNKNOWN" => [File("private", "a.txt", "1")],
            _ => [File("src", "../escape.txt", "1")],
        };
        try
        {
            var error = Assert.Throws<StagingException>(() => workspace.Stage(files));
            Assert.Equal(code, error.Code);
            Assert.False(System.IO.File.Exists(Path.Join(environment.ControlledRoot, "escape.txt")));
        }
        finally
        {
            workspace.Cleanup();
        }
    }

    [Fact]
    public void AnAttemptIdentifierCanBeUsedOnlyOnceAndOnlyInItsFixedForm()
    {
        using var identity = AppContainerIdentity.Create(NativeEnvironment.NewAttemptId(), true, []);
        var id = identity.Name["forum.attempt.".Length..];
        var workspace = AttemptWorkspace.Create(environment.ControlledRoot, id, identity.Sid, OfflineBuildRecipe.Areas);
        try
        {
            Assert.Equal("ATTEMPT_EXISTS", Assert.Throws<StagingException>(() => AttemptWorkspace.Create(environment.ControlledRoot, id, identity.Sid, OfflineBuildRecipe.Areas)).Code);
            Assert.Equal("ATTEMPT_ID_INVALID", Assert.Throws<StagingException>(() => AttemptWorkspace.Create(environment.ControlledRoot, "../up", identity.Sid, OfflineBuildRecipe.Areas)).Code);
            Assert.Equal("ATTEMPT_ID_INVALID", Assert.Throws<StagingException>(() => AttemptWorkspace.Create(environment.ControlledRoot, "UPPER", identity.Sid, OfflineBuildRecipe.Areas)).Code);
        }
        finally
        {
            workspace.Cleanup();
        }
    }

    [Fact]
    public void AControlledRootThatIsAJunctionIsRefused()
    {
        var target = Path.Join(environment.Root, "junction-target");
        var link = Path.Join(environment.Root, "junction-root");
        Directory.CreateDirectory(target);
        using (var mklink = Process.Start(new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "cmd.exe"), "/d /c mklink /J \"" + link + "\" \"" + target + "\"") { UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }

        Assert.Equal("ROOT_REPARSE_POINT", Assert.Throws<StagingException>(() => AttemptWorkspace.EnsureControlledRoot(link)).Code);
        Assert.Equal("ROOT_NOT_LOCAL_ABSOLUTE", Assert.Throws<StagingException>(() => AttemptWorkspace.EnsureControlledRoot(@"\\server\share\root")).Code);
        Directory.Delete(link);
    }

    [Theory]
    [InlineData(new[] { "plain" }, "x plain")]
    [InlineData(new[] { "with space" }, "x \"with space\"")]
    [InlineData(new[] { "quote\"inside" }, "x \"quote\\\"inside\"")]
    [InlineData(new[] { @"C:\dir with space\" }, "x \"C:\\dir with space\\\\\"")]
    [InlineData(new[] { "" }, "x \"\"")]
    [InlineData(new[] { @"a\\b" }, @"x a\\b")]
    public void CommandLinesQuoteArgumentsForTheWindowsParser(string[] arguments, string expected) =>
        Assert.Equal(expected, ConfinedLauncher.CommandLine("x", arguments));

    [Fact]
    public void AnyConfinementMismatchInTheTokenIsAViolation()
    {
        var good = new TokenFacts("S-1-5-21-1", true, true, "S-1-15-2-9", ["S-1-15-3-1024-1"], TokenFacts.LowIntegrity);
        Assert.Empty(good.Violations("S-1-15-2-9", true, ["S-1-15-3-1024-1"]));

        Assert.Contains("TOKEN_NOT_APPCONTAINER", (good with { IsAppContainer = false, AppContainerSid = null }).Violations("S-1-15-2-9", true, ["S-1-15-3-1024-1"]));
        Assert.Contains("TOKEN_APPCONTAINER_SID_MISMATCH", good.Violations("S-1-15-2-8", true, ["S-1-15-3-1024-1"]));
        Assert.Contains("TOKEN_NOT_LPAC", (good with { IsLessPrivilegedAppContainer = false }).Violations("S-1-15-2-9", true, ["S-1-15-3-1024-1"]));
        Assert.Contains("TOKEN_LPAC_UNVERIFIED", (good with { IsLessPrivilegedAppContainer = null }).Violations("S-1-15-2-9", true, ["S-1-15-3-1024-1"]));
        Assert.Contains("TOKEN_CAPABILITY_MISMATCH", (good with { Capabilities = ["S-1-15-3-1024-1", "S-1-15-3-1"] }).Violations("S-1-15-2-9", true, ["S-1-15-3-1024-1"]));
        Assert.Contains("TOKEN_INTEGRITY_NOT_LOW", (good with { IntegrityLevel = "S-1-16-8192" }).Violations("S-1-15-2-9", true, ["S-1-15-3-1024-1"]));
    }

    private static StagedFile File(string area, string path, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new StagedFile(area, path, bytes, AttemptWorkspace.Digest(bytes));
    }

    private static string Sddl(string directory) =>
        new DirectoryInfo(directory).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
}
