using CHDMounter.Interfaces;
using CHDMounter.Models;
using CHDMounter.Mounting.Dokan;
using CHDMounter.Mounting.Fuse;
using CHDMounter.Mounting.WinFsp;

namespace CHDMounter.Mounting;

/// <summary>
///     Routes mount operations to the backend selected in the application settings
///     (Dokan or WinFsp on Windows, FUSE on Linux and macOS). Backend instances are
///     created lazily and kept so a backend can be switched between mounts without
///     restarting the application.
/// </summary>
internal sealed class MountService : IMountService
{
    private readonly ILoggingService _loggingService;
    private readonly ISettingsService _settingsService;
    private readonly Lock _mountLock = new();
    private readonly List<IMountService> _backends = [];
    private IMountService[] _backendsSnapshot = [];

    /// <summary>
    ///     Initializes a new instance of the <see cref="MountService" /> class.
    /// </summary>
    /// <param name="loggingService">The logging service for recording mount operations.</param>
    /// <param name="settingsService">The settings service providing the selected mount backend.</param>
    public MountService(ILoggingService loggingService, ISettingsService settingsService)
    {
        _loggingService = loggingService;
        _settingsService = settingsService;
    }

    /// <inheritdoc />
    public bool IsMounted
    {
        get
        {
            // Read from a snapshot without taking the mount lock: a mount operation
            // holds that lock for the duration of parsing and the FUSE init wait, and
            // querying state from the UI thread must never block on it.
            var snapshot = Volatile.Read(ref _backendsSnapshot);
            return snapshot.Any(static backend => backend.IsMounted);
        }
    }

    /// <inheritdoc />
    public string MountPoint
    {
        get
        {
            var snapshot = Volatile.Read(ref _backendsSnapshot);
            return snapshot.FirstOrDefault(static backend => backend.IsMounted)?.MountPoint ?? "";
        }
    }

    /// <inheritdoc />
    public bool CanMount()
    {
        lock (_mountLock)
        {
            return GetBackend(SelectedBackend).CanMount();
        }
    }

    /// <inheritdoc />
    public void Mount(string chdPath, string? mountPoint, ConsoleType consoleType, bool includeSubchannel = false)
    {
        lock (_mountLock)
        {
            if (_backends.Any(static backend => backend.IsMounted))
                throw new InvalidOperationException("Already mounted.");

            var selectedBackend = SelectedBackend;
            var backend = GetBackend(selectedBackend);
            _loggingService.Log($"Mount core: {selectedBackend}.");
            backend.Mount(chdPath, mountPoint, consoleType, includeSubchannel);
        }
    }

    /// <inheritdoc />
    public void Unmount()
    {
        lock (_mountLock)
        {
            // Unmount every backend, not only mounted ones: a backend can still hold
            // session resources after an external unmount cleared its mounted flag.
            foreach (var backend in _backends)
                try
                {
                    backend.Unmount();
                }
                catch (Exception ex)
                {
                    _loggingService.LogUserError($"Failed to unmount {backend.GetType().Name}: {ex.Message}");
                }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_mountLock)
        {
            foreach (var backend in _backends)
                try
                {
                    backend.Dispose();
                }
                catch (Exception ex)
                {
                    _loggingService.LogUserError($"Failed to release the mount backend: {ex.Message}");
                }

            _backends.Clear();
            Volatile.Write(ref _backendsSnapshot, []);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    ///     Gets the backend selected in the settings, restricted to the backends the
    ///     current operating system supports.
    /// </summary>
    private MountBackend SelectedBackend
    {
        get
        {
            var configured = _settingsService.Settings.MountBackend;
            if (OperatingSystem.IsWindows())
                return configured == MountBackend.WinFsp ? MountBackend.WinFsp : MountBackend.Dokan;

            return MountBackend.Fuse;
        }
    }

    private IMountService GetBackend(MountBackend backend)
    {
        if (OperatingSystem.IsWindows())
        {
            if (backend == MountBackend.WinFsp)
            {
                var winFsp = _backends.OfType<WinFspMountService>().FirstOrDefault();
                if (winFsp is null)
                {
                    winFsp = new WinFspMountService(_loggingService);
                    AddBackend(winFsp);
                }

                return winFsp;
            }

            var dokan = _backends.OfType<DokanMountService>().FirstOrDefault();
            if (dokan is null)
            {
                dokan = new DokanMountService(_loggingService);
                AddBackend(dokan);
            }

            return dokan;
        }

        var fuse = _backends.OfType<FuseMountService>().FirstOrDefault();
        if (fuse is null)
        {
            fuse = new FuseMountService(_loggingService);
            AddBackend(fuse);
        }

        return fuse;
    }

    private void AddBackend(IMountService backend)
    {
        _backends.Add(backend);
        Volatile.Write(ref _backendsSnapshot, [.. _backends]);
    }
}
