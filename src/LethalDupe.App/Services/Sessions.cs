using System.Diagnostics;
using LethalDupe.Core;
using LethalDupe.Platform;

namespace LethalDupe.Services;

public interface IUserDialogs
{
    Task<string?> SaveImageAsync(string suggestedName);
    Task<string?> OpenImageAsync();
}

public interface IAppSession
{
    bool IsSample { get; }
    bool IsElevated { get; }
    string ElevationHint { get; }
    Task<DiskInventory> LoadAsync(CancellationToken cancellationToken);
    IBlockDevice Open(PhysicalDisk disk, bool write);
    void PrepareDestination(PhysicalDisk disk, IReadOnlyList<MountedVolume> mounts, string? systemDrive, IOperationLog log);
    DiskInventory? TryReread();
    IBlockDevice OpenSource(PhysicalDisk disk, IOperationLog log, out IDisposable? cleanup);
    void RelaunchElevated();
}

public sealed class SampleAppSession : IAppSession
{
    private readonly SampleComputer _computer = SampleComputer.CreateDemo();

    public bool IsSample => true;
    public bool IsElevated => true;
    public string ElevationHint => "Sample mode is using in-memory disks. No real device will be opened.";

    public Task<DiskInventory> LoadAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new DiskInventory(_computer.Disks, _computer.Mounts, _computer.SystemDrive));

    public IBlockDevice Open(PhysicalDisk disk, bool write) => _computer.Open(disk);

    public void PrepareDestination(PhysicalDisk disk, IReadOnlyList<MountedVolume> mounts, string? systemDrive, IOperationLog log) =>
        log.Info("Sample mode: not unmounting anything on this computer.");

    public DiskInventory? TryReread() => new(_computer.Disks, _computer.Mounts, _computer.SystemDrive);

    public IBlockDevice OpenSource(PhysicalDisk disk, IOperationLog log, out IDisposable? cleanup)
    {
        cleanup = null;
        log.Info("Sample mode: reading a synthetic disk in memory.");
        return _computer.Open(disk);
    }

    public void RelaunchElevated() { }
}

public sealed class HostAppSession : IAppSession
{
    public bool IsSample => false;
    public bool IsElevated => Privileges.IsElevated();
    public string ElevationHint => OperatingSystem.IsWindows()
        ? "Run lethaldupe from an elevated prompt, or approve the Windows prompt."
        : OperatingSystem.IsMacOS()
            ? "Quit and start it with: sudo lethaldupe"
            : "Quit and start it with: sudo lethaldupe   or use the button to try pkexec.";

    public Task<DiskInventory> LoadAsync(CancellationToken cancellationToken) =>
        Task.Run(HostDisks.List, cancellationToken);

    public IBlockDevice Open(PhysicalDisk disk, bool write) => HostDisks.Open(disk, write);

    public void PrepareDestination(PhysicalDisk disk, IReadOnlyList<MountedVolume> mounts, string? systemDrive, IOperationLog log) =>
        DestinationPreparer.Prepare(disk, mounts, systemDrive, log);

    public DiskInventory? TryReread()
    {
        try { return HostDisks.List(); }
        catch { return null; }
    }

    public IBlockDevice OpenSource(PhysicalDisk disk, IOperationLog log, out IDisposable? cleanup)
    {
        cleanup = null;
        if (OperatingSystem.IsWindows())
        {
            var reader = default(IBlockDevice);
            WindowsShadowCopy.TryAttach(disk, log, out reader);
            if (reader != null)
                return reader;
        }

        return HostDisks.Open(disk, write: false);
    }

    public void RelaunchElevated() => Elevation.Relaunch(Launch.Args);
}

public static class Elevation
{
    public static void Relaunch(string[] args)
    {
        var exe = Environment.ProcessPath ?? throw new DiskOperationException("Could not find the lethaldupe executable.");
        var tail = string.Join(' ', args.Select(Quote));
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = tail,
            });
        }
        else if (OperatingSystem.IsLinux())
        {
            Process.Start(new ProcessStartInfo("pkexec", Quote(exe) + " " + tail) { UseShellExecute = false });
        }
        else if (OperatingSystem.IsMacOS())
        {
            var command = exe + " " + tail;
            var script = "do shell script " + Quote(command) + " with administrator privileges";
            Process.Start("osascript", ["-e", script]);
        }

        Environment.Exit(0);
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
}
