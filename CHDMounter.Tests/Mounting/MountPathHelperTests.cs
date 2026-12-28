using CHDMounter.Mounting;

namespace CHDMounter.Tests.Mounting;

public class MountPathHelperTests
{
    // --- IsDriveLetterMountPoint ---

    [Theory]
    [InlineData("M:", true)]
    [InlineData("m:", true)]
    [InlineData("M:\\", true)]
    [InlineData("M:\\folder", false)]
    [InlineData("folder", false)]
    [InlineData("folder\\M:", false)]
    [InlineData("", false)]
    [InlineData("C", false)]
    [InlineData("1:", false)]
    public void IsDriveLetterMountPointClassifies(string mountPoint, bool expected)
    {
        Assert.Equal(expected, MountPathHelper.IsDriveLetterMountPoint(mountPoint));
    }

    // --- BuildFolderMountCandidates ---

    [Fact]
    public void BuildFolderMountCandidatesReturnsFiveCandidates()
    {
        var candidates = MountPathHelper.BuildFolderMountCandidates(@"C:\games\My Game.chd");

        Assert.Equal(5, candidates.Count);
    }

    [Fact]
    public void BuildFolderMountCandidatesAddsSuffixedFallbacks()
    {
        var candidates = MountPathHelper.BuildFolderMountCandidates(@"C:\games\Game.chd");

        Assert.EndsWith("Game", candidates[0], StringComparison.Ordinal);
        Assert.EndsWith("Game (2)", candidates[1], StringComparison.Ordinal);
        Assert.EndsWith("Game (5)", candidates[4], StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFolderMountCandidatesAreInsideMountBaseDirectory()
    {
        var candidates = MountPathHelper.BuildFolderMountCandidates(@"C:\games\Game.chd");

        Assert.All(candidates,
            candidate => Assert.StartsWith(MountPathHelper.MountBaseDirectory, candidate, StringComparison.Ordinal));
    }

    [Fact]
    public void BuildFolderMountCandidatesSanitizesInvalidCharacters()
    {
        var candidates = MountPathHelper.BuildFolderMountCandidates(@"C:\games\a:b*c?.chd");
        var invalid = Path.GetInvalidFileNameChars();

        Assert.All(candidates, candidate =>
        {
            var name = Path.GetFileName(candidate);
            Assert.DoesNotContain(name, c => invalid.Contains(c));
        });
    }

    [Fact]
    public void BuildFolderMountCandidatesFallsBackForEmptyName()
    {
        var candidates = MountPathHelper.BuildFolderMountCandidates(@"C:\games\.chd");

        Assert.Equal("CHD", Path.GetFileName(candidates[0]));
        Assert.Equal("CHD (2)", Path.GetFileName(candidates[1]));
    }

    [Fact]
    public void BuildFolderMountCandidatesDoesNotEscapeMountBaseDirectory()
    {
        foreach (var name in new[] { "..", ".", " ... ", "trailing. " })
        {
            var candidates = MountPathHelper.BuildFolderMountCandidates($@"C:\games\{name}.chd");

            Assert.All(candidates, candidate =>
            {
                var fileName = Path.GetFileName(candidate);
                Assert.False(string.IsNullOrEmpty(fileName));
                Assert.False(string.Equals(fileName, ".", StringComparison.Ordinal));
                Assert.False(string.Equals(fileName, "..", StringComparison.Ordinal));
                Assert.EndsWith(fileName, candidate, StringComparison.Ordinal);
                Assert.StartsWith(MountPathHelper.MountBaseDirectory, candidate, StringComparison.Ordinal);
                Assert.DoesNotContain($"{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}", candidate, StringComparison.Ordinal);
            });
        }
    }

    [Fact]
    public void BuildFolderMountCandidatesAvoidsReservedWindowsDeviceNames()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var candidates = MountPathHelper.BuildFolderMountCandidates(@"C:\games\CON.chd");

        var invalid = Path.GetInvalidFileNameChars();
        Assert.All(candidates, candidate =>
        {
            var name = Path.GetFileName(candidate);
            Assert.False(name.Equals("CON", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(name, c => invalid.Contains(c));
        });
    }

    // --- EnsureFolderMountPoint ---

    [Fact]
    public void EnsureFolderMountPointCreatesMissingDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "chdmounter-mount-" + Guid.NewGuid().ToString("N"));
        try
        {
            MountPathHelper.EnsureFolderMountPoint(path);

            Assert.True(Directory.Exists(path));
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
    }

    [Fact]
    public void EnsureFolderMountPointAcceptsExistingDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "chdmounter-mount-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            MountPathHelper.EnsureFolderMountPoint(path);

            Assert.True(Directory.Exists(path));
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
    }

    [Fact]
    public void EnsureFolderMountPointRejectsExistingFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => MountPathHelper.EnsureFolderMountPoint(path));

            Assert.Contains("mount point", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("existing file", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // --- TryPrepareWinFspMountPoint ---

    [Fact]
    public void TryPrepareWinFspMountPointRejectsExistingFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            Assert.False(MountPathHelper.TryPrepareWinFspMountPoint(path));
            Assert.True(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TryPrepareWinFspMountPointAllowsMissingDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "chdmounter-winfsp-" + Guid.NewGuid().ToString("N"));

        Assert.True(MountPathHelper.TryPrepareWinFspMountPoint(path));
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void TryPrepareWinFspMountPointDeletesEmptyDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "chdmounter-winfsp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            Assert.True(MountPathHelper.TryPrepareWinFspMountPoint(path));
            Assert.False(Directory.Exists(path));
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
    }

    [Fact]
    public void TryPrepareWinFspMountPointRejectsNonEmptyDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "chdmounter-winfsp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "file.txt"), "x");
        try
        {
            Assert.False(MountPathHelper.TryPrepareWinFspMountPoint(path));
            Assert.True(Directory.Exists(path));
        }
        finally
        {
            Directory.Delete(path, true);
        }
    }

    // --- GetVolumeCreationTime ---

    [Fact]
    public void GetVolumeCreationTimeReturnsFileWriteTime()
    {
        var path = Path.GetTempFileName();
        try
        {
            var expected = File.GetLastWriteTimeUtc(path);

            var result = MountPathHelper.GetVolumeCreationTime(path);

            Assert.Equal(expected, result);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void GetVolumeCreationTimeFallsBackForInvalidPath()
    {
        var before = DateTime.UtcNow;

        // A NUL character always makes the path invalid, so the fallback is exercised
        // deterministically regardless of which drives exist on the test machine.
        var result = MountPathHelper.GetVolumeCreationTime("\0missing.chd");

        Assert.InRange(result, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
    }
}
