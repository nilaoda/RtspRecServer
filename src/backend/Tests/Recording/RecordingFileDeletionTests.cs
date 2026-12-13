using RtspRecServer.Server.Recording;

namespace RtspRecServer.Tests.Recording;

public class RecordingFileDeletionTests
{
    [Fact]
    public void Delete_RemovesTsAndSidecarLog()
    {
        var root = CreateRoot();
        try
        {
            var ts = Path.Combine(root, "节目_20260101120000.ts");
            var log = Path.ChangeExtension(ts, ".log");
            File.WriteAllBytes(ts, new byte[16]);
            File.WriteAllText(log, "log");

            var result = Delete(root, ["节目_20260101120000.ts"], new HashSet<string>(), "127.0.0.1");

            Assert.Equal(1, result.Succeeded);
            Assert.Empty(result.FailedItems);
            Assert.False(File.Exists(ts));
            Assert.False(File.Exists(log));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("../outside.ts")]
    [InlineData("sub/inside.ts")]
    [InlineData("/etc/passwd.ts")]
    [InlineData("C:evil.ts")]
    [InlineData("movie.mp4")]
    [InlineData("..")]
    public void Delete_RejectsUnsafeNames(string fileName)
    {
        var root = CreateRoot();
        try
        {
            var result = Delete(root, [fileName], new HashSet<string>(), null);

            Assert.Equal(0, result.Succeeded);
            Assert.Single(result.FailedItems);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Delete_RejectsActiveRecording()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "active.ts");
            File.WriteAllBytes(path, [1, 2, 3]);
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(path) };

            var result = Delete(root, ["active.ts"], active, null);

            Assert.Equal(0, result.Succeeded);
            Assert.Single(result.FailedItems);
            Assert.Equal("文件正在录制中", result.FailedItems[0].Reason);
            Assert.True(File.Exists(path));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(251)]
    public void Protection_BlocksDeletionUntilExplicitUnlockAndKeepsLog(int stemLength)
    {
        var root = CreateRoot();
        try
        {
            var name = new string('a', stemLength) + ".ts";
            var path = Path.Combine(root, name);
            var log = Path.ChangeExtension(path, ".log");
            File.WriteAllText(path, "录像");
            File.WriteAllText(log, "日志");
            File.WriteAllText(Path.Combine(root, "other.ts"), "其他");
            var active = new HashSet<string>();

            Assert.Null(RecordingFileProtection.TrySet(root, name, true, active));
            Assert.True(RecordingFileProtection.IsProtected(path));
            var result = Delete(root, [name, "other.ts"], active, null);
            Assert.Equal(["other.ts"], result.SucceededFiles);
            Assert.Contains("受保护", Assert.Single(result.FailedItems).Reason);
            Assert.True(File.Exists(log));

            active.Add(path);
            Assert.Equal("文件正在录制中", RecordingFileProtection.TrySet(root, name, false, active));
            active.Clear();
            Assert.Null(RecordingFileProtection.TrySet(root, name, false, active));
            Assert.False(RecordingFileProtection.IsProtected(path));
            Assert.Equal(1, Delete(root, [name], active, null).Succeeded);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Protection_RejectsForeignMarkerAndDanglingLinkWithoutDeletingEitherFile()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "keep.ts");
            var marker = path + ".lock";
            var active = new HashSet<string>();
            File.WriteAllText(path, "录像");
            File.WriteAllText(marker, "其他程序");
            Assert.NotNull(RecordingFileProtection.TrySet(root, "keep.ts", true, active));
            Assert.NotNull(RecordingFileProtection.TrySet(root, "keep.ts", false, active));
            Assert.Equal("其他程序", File.ReadAllText(marker));
            Assert.Single(Delete(root, ["keep.ts"], active, null).FailedItems);

            if (!OperatingSystem.IsWindows())
            {
                File.Delete(marker);
                File.CreateSymbolicLink(marker, Path.Combine(root, "missing"));
                Assert.NotNull(RecordingFileProtection.TrySet(root, "keep.ts", false, active));
                Assert.Single(Delete(root, ["keep.ts"], active, null).FailedItems);
                Assert.NotNull(new FileInfo(marker).LinkTarget);
            }
            Assert.True(File.Exists(path));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Delete_ReportsMissingFileAndKeepsMixedResults()
    {
        var root = CreateRoot();
        try
        {
            File.WriteAllBytes(Path.Combine(root, "ok.ts"), [1]);

            var result = Delete(root, ["ok.ts", "missing.ts"], new HashSet<string>(), null);

            Assert.Equal(1, result.Succeeded);
            Assert.Equal(1, result.Failed);
            Assert.Equal(["ok.ts"], result.SucceededFiles);
            Assert.Equal("missing.ts", result.FailedItems[0].FileName);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Delete_IgnoresEmptyAndDuplicateNames()
    {
        var root = CreateRoot();
        try
        {
            File.WriteAllBytes(Path.Combine(root, "a.ts"), [1]);

            var result = Delete(root, ["a.ts", " a.ts ", "", "   "], new HashSet<string>(), null);

            Assert.Equal(1, result.Succeeded);
            Assert.Equal(0, result.Failed);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Delete_RejectsSymlinkPointingOutsideRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows 创建符号链接通常需要额外权限
            return;
        }

        var root = CreateRoot();
        var outside = CreateRoot();
        try
        {
            var target = Path.Combine(outside, "secret.ts");
            File.WriteAllBytes(target, [1]);
            File.CreateSymbolicLink(Path.Combine(root, "link.ts"), target);

            var result = Delete(root, ["link.ts"], new HashSet<string>(), null);

            Assert.Equal(0, result.Succeeded);
            Assert.Single(result.FailedItems);
            Assert.Equal("不允许删除符号链接", result.FailedItems[0].Reason);
            Assert.True(File.Exists(target));
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void Delete_RejectsOverlongAndControlCharacterNames()
    {
        var root = CreateRoot();
        try
        {
            var overlong = Delete(root, [new string('a', 256) + ".ts"], new HashSet<string>(), null);
            Assert.Equal("文件名不合法", overlong.FailedItems[0].Reason);

            var control = Delete(root, ["evil\nname.ts"], new HashSet<string>(), null);
            Assert.Equal("文件名不合法", control.FailedItems[0].Reason);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static Shared.RecordingFileDeleteResult Delete(
        string root, IEnumerable<string> names, IReadOnlySet<string> activePaths, string? clientIp)
    {
        return RecordingFileDeletion.Delete(names, name => RecordingFileDeletion.TryDelete(root, name, activePaths, clientIp));
    }

    private static string CreateRoot()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"rtsp-delete-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}