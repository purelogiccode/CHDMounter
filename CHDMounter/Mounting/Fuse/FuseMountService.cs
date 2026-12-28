using CHDMounter.Interfaces;
using CHDMounter.Services;
using CHDMounter.Views;
using FuseSharp;
using VideoGameFileSystemParser.Parsers;

namespace CHDMounter.Mounting.Fuse;

/// <summary>
///     Mounts and unmounts CHD disc images as virtual drives using FUSE 3
///     (libfuse3 on Linux, macFUSE on macOS).
/// </summary>
internal sealed class FuseMountService : IMountService
{
    private readonly ILoggingService _loggingService;
    private readonly Lock _mountLock = new();
    private readonly Lock _stateLock = new();
    private IDiscVolume? _volume;
    private FuseFileSystem? _fileSystem;
    private Thread? _mountThread;
    private bool _isMounted;

    /// <summary>
    ///     Initializes a new instance of the <see cref="FuseMountService" /> class.
    /// </summary>
    /// <param name="loggingService">The logging service for recording mount operations.</param>
    public FuseMountService(ILoggingService loggingService)
    {
        _loggingService = loggingService;
    }

    /// <inheritdoc />
    public bool IsMounted
    {
        get
        {
            lock (_stateLock)
            {
                return _isMounted;
            }
        }
    }

    /// <inheritdoc />
    public string MountPoint { get; private set; } = "";

    /// <inheritdoc />
    public bool CanMount()
    {
        // A capability probe must not print installation guidance; Mount() reports it.
        return FuseAvailability.Check(out _, candidates: null, printInstructions: false);
    }

    /// <inheritdoc />
    public void Mount(string chdPath, string? mountPoint, ConsoleType consoleType, bool includeSubchannel = false)
    {
        lock (_mountLock)
        {
            if (IsMounted)
                throw new InvalidOperationException("Already mounted.");

            if (!FuseAvailability.Check(out _))
            {
                // Missing FUSE library is an environment issue, not an app bug: no bug report.
                _loggingService.LogUserError(
                    "FUSE 3 library not found. Install libfuse3 (Linux) or macFUSE (macOS) to mount CHD files.");
                ShowFuseNotInstalledDialog();
                return;
            }

            _loggingService.Log($"Opening and parsing CHD: {chdPath} as {consoleType} (FUSE)...");

            try
            {
                IDiscVolume volume;
                if (includeSubchannel)
                {
                    if (!CueBin2448Volume.TryCreate(chdPath, out var subchannelVolume, out var error))
                    {
                        _loggingService.LogUserError(
                            $"Failed to open or parse CHD as {consoleType} (2448-byte CUE/BIN): " +
                            $"{error ?? "unknown reason"}. Try a different console type.");
                        return;
                    }

                    volume = subchannelVolume!;
                }
                else
                {
                    var container = new ChdContainer(chdPath);
                    var handedOff = false;
                    try
                    {
                        if (!container.MountAndParse(consoleType))
                        {
                            // A parse failure usually means the wrong console type was selected for this
                            // disc. This is expected user error, not an app bug: no bug report.
                            _loggingService.LogUserError(
                                $"Failed to open or parse CHD as {consoleType}: {container.LastError ?? "unknown reason"}. " +
                                "Try a different console type.");
                            return;
                        }

                        volume = new ChdContainerVolume(container);
                        handedOff = true;
                    }
                    finally
                    {
                        if (!handedOff)
                            container.Dispose();
                    }
                }

                _volume = volume;
                _loggingService.Log($"Parsing complete. Volume: {volume.VolumeName}");

                var creationTime = MountPathHelper.GetVolumeCreationTime(chdPath);
                var candidates = ResolveMountCandidates(chdPath, mountPoint);
                Exception? lastError = null;

                for (var i = 0; i < candidates.Count; i++)
                {
                    MountPoint = candidates[i];
                    _loggingService.Log($"Mounting at {MountPoint} (FUSE)...");

                    try
                    {
                        // FUSE requires the mount point directory to exist before mounting.
                        // A path that exists as a file is reported as a user error instead
                        // of an unhandled IOException.
                        MountPathHelper.EnsureFolderMountPoint(MountPoint);
                        StartMount(MountPoint, creationTime);
                        _loggingService.Log($"Mounted at {MountPoint} (FUSE).");
                        return;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        StopMount(disposeContainer: false);
                        if (i < candidates.Count - 1)
                            _loggingService.Log(
                                $"Mount point {MountPoint} is unavailable ({ex.Message}). Trying next...");
                    }
                }

                throw lastError ?? new InvalidOperationException("No available mount point found.");
            }
            finally
            {
                if (!IsMounted)
                {
                    StopMount(disposeContainer: true);
                    MountPoint = "";
                }
            }
        }
    }

    /// <inheritdoc />
    public void Unmount()
    {
        lock (_mountLock)
        {
            var wasMounted = IsMounted;
            if (!wasMounted && _fileSystem is null && _mountThread is null && _volume is null)
                return;

            _loggingService.Log(wasMounted
                ? $"Unmounting {MountPoint} (FUSE)..."
                : "Cleaning up FUSE session resources after an external unmount...");

            try
            {
                StopMount(disposeContainer: true);
            }
            catch (Exception ex)
            {
                // Unmount races (already unmounted externally) are environmental, not app bugs.
                _loggingService.LogUserError($"Unmount failed: {ex.Message}");
            }

            MountPoint = "";
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Unmount();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    ///     Starts the blocking FUSE session on a dedicated background thread and waits until
    ///     the FUSE init callback reports the mount as live (or the thread exits with failure).
    /// </summary>
    /// <param name="mountPoint">The existing directory to mount on.</param>
    /// <param name="creationTime">The volume creation time.</param>
    private void StartMount(string mountPoint, DateTime creationTime)
    {
        var volume = new ChdFuseVolume(_volume!, creationTime);
        var fileSystem = new FuseFileSystem(volume);
        var mountedSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _fileSystem = fileSystem;
        FileSystemExitCode = -1;

        var thread = new Thread(() =>
        {
            try
            {
                FileSystemExitCode = fileSystem.Run(mountPoint, debug: false, () =>
                {
                    lock (_stateLock)
                    {
                        _isMounted = true;
                    }

                    mountedSource.TrySetResult(true);
                });
            }
            catch (Exception ex)
            {
                _loggingService.LogError("FUSE mount thread failed", ex);
            }
            finally
            {
                lock (_stateLock)
                {
                    _isMounted = false;
                }

                mountedSource.TrySetResult(false);
            }
        })
        {
            IsBackground = true,
            Name = "CHDMounter FUSE"
        };

        _mountThread = thread;
        thread.Start();

        // The session blocks until unmounted, so a signal/timeout is the only completion
        // the caller can observe while mounting.
        if (!mountedSource.Task.Wait(TimeSpan.FromSeconds(30)))
        {
            fileSystem.Exit();
            throw new TimeoutException($"Timed out mounting the FUSE volume at {mountPoint}.");
        }

        if (!IsMounted)
            throw new IOException(
                $"FUSE mount failed at {mountPoint} (exit code {FileSystemExitCode}). {BuildFailureGuidance()}");
    }

    /// <summary>
    ///     Gets platform-specific guidance for a failed FUSE session. The message is shown as a
    ///     user error, so it must contain "FUSE" to stay classified as an environment failure.
    /// </summary>
    internal static string BuildFailureGuidance()
    {
        return OperatingSystem.IsMacOS()
            ? "On macOS, make sure a macFUSE version compatible with this macOS release is installed and its " +
              "file system extension is enabled in System Settings > General > Login Items & Extensions > " +
              "File System Extensions, then try again."
            : "On Linux, make sure libfuse3 is installed and /dev/fuse is accessible, then try again.";
    }

    private int FileSystemExitCode { get; set; } = -1;

    /// <summary>
    ///     Requests the FUSE session to exit and releases the mount resources.
    /// </summary>
    /// <param name="disposeContainer">
    ///     When <c>true</c>, the mounted disc volume is disposed as well. Retried mount
    ///     candidates keep the volume alive.
    /// </param>
    private void StopMount(bool disposeContainer)
    {
        try
        {
            _fileSystem?.Exit();
        }
        catch (Exception ex)
        {
            _loggingService.LogUserError($"FUSE session exit failed: {ex.Message}");
        }

        _mountThread?.Join(TimeSpan.FromSeconds(10));
        _mountThread = null;
        _fileSystem = null;
        lock (_stateLock)
        {
            _isMounted = false;
        }

        if (disposeContainer)
        {
            _volume?.Dispose();
            _volume = null;
        }
    }

    /// <summary>
    ///     Picks the directory to mount on: the explicit mount point when given, otherwise a
    ///     folder derived from the CHD file name (with suffixed fallbacks for stale mounts).
    /// </summary>
    /// <param name="chdPath">The CHD file path.</param>
    /// <param name="mountPoint">The user-requested mount point, or <c>null</c> to auto-assign.</param>
    /// <returns>The candidate mount point directories, in priority order.</returns>
    private static List<string> ResolveMountCandidates(string chdPath, string? mountPoint)
    {
        return !string.IsNullOrEmpty(mountPoint)
            ? [mountPoint]
            : MountPathHelper.BuildFolderMountCandidates(chdPath);
    }

    private static void ShowFuseNotInstalledDialog()
    {
        var isMac = OperatingSystem.IsMacOS();
        var message = isMac
            ? "macFUSE (libfuse3) is required to mount CHD files as virtual drives. " +
              "It does not appear to be installed on this system.\n\n" +
              "Would you like to open the macFUSE download page?"
            : "The FUSE 3 library (libfuse3) is required to mount CHD files as virtual drives. " +
              "It does not appear to be installed on this system.\n\n" +
              "Would you like to open the FUSE project page for installation instructions?";

        // Shown without blocking the mount worker so no mount lock is held while the
        // dialog waits for the UI thread (prevents a UI-thread Unmount/exit deadlock).
        Dialogs.ConfirmLater("FUSE Library Not Found", message,
            () => PlatformHelper.OpenUrl(isMac ? "https://macfuse.io" : "https://github.com/libfuse/libfuse"));
    }
}
