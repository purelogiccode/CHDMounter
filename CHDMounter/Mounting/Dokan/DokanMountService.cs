using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CHDMounter.Interfaces;
using CHDMounter.Services;
using CHDMounter.Views;
using DokanNet;
using DokanNet.Logging;
using VideoGameFileSystemParser.Parsers;
using DokanDriver = DokanNet.Dokan;

namespace CHDMounter.Mounting.Dokan;

/// <summary>
///     Mounts and unmounts CHD disc images as virtual drives using the Dokan file system driver.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DokanMountService : IMountService
{
    private readonly ILoggingService _loggingService;
    private readonly Lock _mountLock = new();
    private IDiscVolume? _volume;
    private ChdFs? _currentFs;
    private DokanInstance? _dokanInstance;
    private DokanDriver? _dokan;

    /// <summary>
    ///     Initializes a new instance of the <see cref="DokanMountService" /> class.
    /// </summary>
    /// <param name="loggingService">The logging service for recording mount operations.</param>
    public DokanMountService(ILoggingService loggingService)
    {
        _loggingService = loggingService;
    }

    /// <inheritdoc />
    public bool IsMounted { get; private set; }

    /// <inheritdoc />
    public string MountPoint { get; private set; } = "";

    /// <inheritdoc />
    public bool CanMount()
    {
        return IsDokanInstalled();
    }

    /// <inheritdoc />
    public void Mount(string chdPath, string? mountPoint, ConsoleType consoleType, bool includeSubchannel = false)
    {
        lock (_mountLock)
        {
            if (IsMounted)
                throw new InvalidOperationException("Already mounted.");

            if (!IsDokanInstalled())
            {
                // Missing driver is an environment issue, not an app bug: log without filing a bug report.
                _loggingService.LogUserError("Dokan driver not found. Unable to mount CHD.");
                ShowDokanNotInstalledDialog();
                return;
            }

            _loggingService.Log($"Opening and parsing CHD: {chdPath} as {consoleType}...");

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
                            // disc (e.g. trying CDi/ThreeDo/GenericIso9660 on a non-matching image).
                            // This is expected user error, not an app bug: log without filing a bug report.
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

                // Per-session or elevated-session drives can be invisible to
                // DriveInfo.GetDrives(), so the picked letter may already be in use.
                // Enumerate candidates and retry when Dokan cannot mount at one.
                // An explicitly requested drive letter is tried first, then falls
                // back to auto-assigned available letters if it is unavailable.
                // Folder-path mount points are used as-is (no fallback).
                var candidates = string.IsNullOrEmpty(mountPoint)
                    ? DriveHelper.GetAvailableDriveLetters().ToList()
                    : MountPathHelper.IsDriveLetterMountPoint(mountPoint)
                        ? [mountPoint, .. DriveHelper.GetAvailableDriveLetters()]
                        : [mountPoint];

                _currentFs = new ChdFs(_volume, _loggingService);

                var dokan = new DokanDriver(new DokanPrefixedLogger(_loggingService));
                _dokan = dokan;
                Exception? lastError = null;

                for (var i = 0; i < candidates.Count; i++)
                {
                    MountPoint = candidates[i];
                    _loggingService.Log($"Mounting at {MountPoint}...");

                    try
                    {
                        // Folder mount points must exist before Dokan can attach to them;
                        // a missing directory produces "Can't assign a drive letter or mount
                        // point". Created inside the retry guard so an unusable path does not
                        // abort the remaining candidates. A path that exists as a file is
                        // reported as a user error instead of an unhandled IOException.
                        if (!MountPathHelper.IsDriveLetterMountPoint(MountPoint))
                            MountPathHelper.EnsureFolderMountPoint(MountPoint);

                        var builder = new DokanInstanceBuilder(dokan)
                            .ConfigureOptions(options =>
                            {
                                options.Options = DokanOptions.RemovableDrive;
                                options.MountPoint = MountPoint;
                            });

                        _dokanInstance = builder.Build(_currentFs);
                        IsMounted = true;
                        _loggingService.Log($"Mounted at {MountPoint}.");
                        return;
                    }
                    catch (Exception ex)
                    {
                        if (candidates.Count == 1)
                            throw TranslateMountFailure(ex);

                        // The drive letter may be used by another volume (per-session
                        // drives can be invisible to DriveInfo.GetDrives()). Try the next one.
                        lastError = ex;
                        if (i < candidates.Count - 1)
                            _loggingService.Log(
                                $"Mount point {MountPoint} is unavailable ({ex.Message}). Trying next...");
                    }
                }

                throw lastError is not null
                    ? TranslateMountFailure(lastError)
                    : new InvalidOperationException("No available drive letter found. All drive letters are in use.");
            }
            finally
            {
                if (!IsMounted)
                {
                    _dokanInstance?.Dispose();
                    _dokanInstance = null;
                    _dokan?.Dispose();
                    _dokan = null;

                    // ChdFs owns and disposes the container: only dispose the container
                    // directly when the wrapper was never created.
                    if (_currentFs is not null)
                    {
                        _currentFs.Dispose();
                        _currentFs = null;
                    }
                    else
                    {
                        _volume?.Dispose();
                    }

                    _volume = null;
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
            if (!wasMounted && _dokanInstance is null && _dokan is null && _currentFs is null && _volume is null)
                return;

            if (wasMounted)
                _loggingService.Log($"Unmounting {MountPoint}...");

            if (_dokanInstance is not null)
                try
                {
                    _dokanInstance.Dispose();
                }
                catch (Exception ex)
                {
                    // Unmount races are environmental, not app bugs: no bug report.
                    _loggingService.LogUserError($"Error during unmount: {ex.Message}");
                }

            _dokanInstance = null;
            _dokan?.Dispose();
            _dokan = null;

            // ChdFs owns and disposes the container; only dispose the container directly
            // when the wrapper does not exist.
            if (_currentFs is not null)
            {
                _currentFs.Dispose();
                _currentFs = null;
            }
            else
            {
                _volume?.Dispose();
            }

            _volume = null;
            IsMounted = false;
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

    [DllImport("dokan2.dll", ExactSpelling = true)]
    private static extern uint DokanVersion();

    private static bool IsDokanInstalled()
    {
        try
        {
            return DokanVersion() > 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static Exception TranslateMountFailure(Exception lastError)
    {
        if (lastError.Message.Contains("drive letter or mount point", StringComparison.OrdinalIgnoreCase))
            return new InvalidOperationException(
                "Dokan could not assign any drive letter or mount point. The Dokan driver may not be running or " +
                "may be installed incorrectly; check that the Dokan service is active and that requested mount " +
                "points are not already in use. Try again after restarting the driver or reinstalling Dokan.",
                lastError);

        if (lastError.Message.Contains("Dokan", StringComparison.OrdinalIgnoreCase) &&
            lastError.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return new InvalidOperationException(
                $"Dokan driver is not available ({lastError.Message}). Install Dokan to mount CHD files.", lastError);

        return lastError;
    }

    private static void ShowDokanNotInstalledDialog()
    {
        const string message =
            "The Dokan file system driver (dokan2.dll) is required to mount CHD files as virtual drives. " +
            "It does not appear to be installed on this system.\n\n" +
            "Would you like to open the Dokan download page?";

        // Shown without blocking the mount worker so no mount lock is held while the
        // dialog waits for the UI thread (prevents a UI-thread Unmount/exit deadlock).
        Dialogs.ConfirmLater("Dokan Driver Not Found", message,
            () => PlatformHelper.OpenUrl("https://github.com/dokan-dev/dokany/releases"));
    }
}

/// <summary>
///     An adapter that routes Dokan log messages to the application's <see cref="ILoggingService" />.
/// </summary>
internal class DokanPrefixedLogger : ILogger
{
    private readonly ILoggingService _loggingService;

    /// <summary>
    ///     Initializes a new instance of the <see cref="DokanPrefixedLogger" /> class.
    /// </summary>
    /// <param name="loggingService">The logging service to write messages to.</param>
    internal DokanPrefixedLogger(ILoggingService loggingService)
    {
        _loggingService = loggingService;
    }

    /// <inheritdoc />
    public bool DebugEnabled => false;

    public void Debug(string message, params object[] args)
    {
        _loggingService.Log($"[Dokan:DBG] {string.Format(CultureInfo.InvariantCulture, message, args)}");
    }

    public void Info(string message, params object[] args)
    {
        _loggingService.Log($"[Dokan:INF] {string.Format(CultureInfo.InvariantCulture, message, args)}");
    }

    public void Warn(string message, params object[] args)
    {
        _loggingService.Log($"[Dokan:WRN] {string.Format(CultureInfo.InvariantCulture, message, args)}");
    }

    public void Error(string message, params object[] args)
    {
        _loggingService.LogError($"[Dokan] {string.Format(CultureInfo.InvariantCulture, message, args)}");
    }

    public void Fatal(string message, params object[] args)
    {
        _loggingService.LogError($"[Dokan] {string.Format(CultureInfo.InvariantCulture, message, args)}");
    }
}