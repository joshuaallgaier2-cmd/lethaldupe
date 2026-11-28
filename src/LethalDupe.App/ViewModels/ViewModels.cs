using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LethalDupe.Core;
using LethalDupe.Controls;
using LethalDupe.Platform;
using LethalDupe.Services;

namespace LethalDupe.ViewModels;

public abstract class ViewModelBase : ObservableObject;

public partial class ShellViewModel : ViewModelBase
{
    public ShellViewModel(IAppSession session)
    {
        Session = session;
        Page = new DiskListViewModel(this);
    }

    public IAppSession Session { get; }
    public IUserDialogs? Dialogs { get; set; }

    [ObservableProperty] public partial ViewModelBase Page { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? CloseWarning { get; set; }

    public void ShowDisks()
    {
        CloseWarning = null;
        Page = new DiskListViewModel(this);
    }
}

public partial class DiskListViewModel : ViewModelBase
{
    private readonly ShellViewModel _shell;

    public DiskListViewModel(ShellViewModel shell)
    {
        _shell = shell;
        _ = RefreshAsync();
    }

    public ObservableCollection<DiskRowViewModel> Disks { get; } = [];
    public bool IsSample => _shell.Session.IsSample;
    public bool ShowElevation => !_shell.Session.IsElevated && !IsSample;
    public string ElevationHint => _shell.Session.ElevationHint;
    public string VersionText => "lethaldupe " + AppVersion.Current;

    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "Looking for disks…";

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsLoading = true;
        Error = null;
        try
        {
            var inventory = await _shell.Session.LoadAsync(CancellationToken.None);
            Disks.Clear();
            var color = 0;
            foreach (var disk in inventory.Disks.OrderBy(d => d.Id, StringComparer.OrdinalIgnoreCase))
            {
                Disks.Add(new DiskRowViewModel(disk, color, OpenClone, OpenImage));
                color += Math.Max(1, disk.Partitions.Count);
            }

            IsEmpty = Disks.Count == 0;
            var privilege = _shell.Session.IsSample ? "sample disks" : _shell.Session.IsElevated ? "administrator" : "not elevated";
            Status = Disks.Count == 0
                ? $"No disks visible · {privilege}"
                : $"{Disks.Count} disk{(Disks.Count == 1 ? "" : "s")} · {privilege}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            IsEmpty = Disks.Count == 0;
            Status = "Could not list disks";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void Restore() => _shell.Page = new JobWizardViewModel(_shell, JobKind.Restore, null);

    [RelayCommand]
    private void Relaunch()
    {
        try { _shell.Session.RelaunchElevated(); }
        catch (Exception ex) { Error = ex.Message; }
    }

    private void OpenClone(PhysicalDisk disk) => _shell.Page = new JobWizardViewModel(_shell, JobKind.Clone, disk);
    private void OpenImage(PhysicalDisk disk) => _shell.Page = new JobWizardViewModel(_shell, JobKind.Image, disk);
}

public partial class DiskRowViewModel : ViewModelBase
{
    private readonly Action<PhysicalDisk> _clone;
    private readonly Action<PhysicalDisk> _image;

    public DiskRowViewModel(PhysicalDisk disk, int colorOrigin, Action<PhysicalDisk> clone, Action<PhysicalDisk> image)
    {
        Disk = disk;
        _clone = clone;
        _image = image;
        var index = 0;
        Slices = disk.Partitions.Select(partition => new DiskSlice
        {
            Label = partition.DisplayName,
            Detail = $"{partition.DisplayName} · {partition.FileSystem ?? "Unknown"} · {ByteSize.Format(partition.LengthBytes)}",
            Offset = partition.OffsetBytes,
            Length = partition.LengthBytes,
            Used = partition.UsedBytes,
            ColorIndex = colorOrigin + index++,
        }).ToList();
        Lines = disk.Partitions.Select(partition => new PartitionLine(
            partition.DisplayName,
            partition.FileSystem ?? "—",
            ByteSize.Format(partition.LengthBytes),
            partition.UsedBytes is { } used ? ByteSize.Format(used) + " used" : "Used space unknown",
            string.IsNullOrWhiteSpace(partition.MountPoint) ? "Not mounted" : partition.MountPoint!)).ToList();
    }

    public PhysicalDisk Disk { get; }
    public IReadOnlyList<DiskSlice> Slices { get; }
    public IReadOnlyList<PartitionLine> Lines { get; }
    public string Title => string.IsNullOrWhiteSpace(Disk.Model) ? Disk.Id : Disk.Model;
    public string SizeText => ByteSize.Format(Disk.SizeBytes);
    public string Meta => $"{Disk.Bus} · {TableName(Disk.TableStyle)} · {Disk.SectorSize}-byte sectors";
    public string PathText => Disk.DevicePath;
    public string IdText => Disk.Id;
    public bool IsSystem => Disk.IsProtectedDestination;
    public bool IsRemovable => Disk.IsRemovable;
    public string Badge => IsSystem ? "System" : IsRemovable ? "Removable" : "Disk";

    [RelayCommand] private void Clone() => _clone(Disk);
    [RelayCommand] private void Image() => _image(Disk);

    private static string TableName(PartitionTableStyle style) => style switch
    {
        PartitionTableStyle.Gpt => "GPT",
        PartitionTableStyle.Mbr => "MBR",
        _ => "No partition table",
    };
}

public sealed record PartitionLine(string Name, string FileSystem, string Size, string Used, string Mount);

public enum JobKind { Clone, Image, Restore }

public enum JobStep { Source, Destination, Partitions, File, Confirm }

public partial class PartitionChoice : ViewModelBase
{
    private readonly JobWizardViewModel _owner;

    public PartitionChoice(JobWizardViewModel owner, DiskPartition partition)
    {
        _owner = owner;
        Partition = partition;
    }

    public DiskPartition Partition { get; }
    public string Title => Partition.DisplayName;
    public string Detail
    {
        get
        {
            var used = Partition.UsedBytes is { } bytes ? ByteSize.Format(bytes) + " used" : "used space unknown";
            var mount = string.IsNullOrWhiteSpace(Partition.MountPoint) ? "not mounted" : Partition.MountPoint;
            return $"{Partition.FileSystem ?? "Unknown filesystem"} · {ByteSize.Format(Partition.LengthBytes)} · {used} · {mount}";
        }
    }

    [ObservableProperty] public partial bool IsSelected { get; set; }
    partial void OnIsSelectedChanged(bool value) => _owner.RefreshPlan();
}

public partial class DestinationChoice : ViewModelBase
{
    private readonly Action<DestinationChoice> _select;

    public DestinationChoice(PhysicalDisk disk, Action<DestinationChoice> select)
    {
        Disk = disk;
        _select = select;
        CanSelect = !disk.IsProtectedDestination;
        Reason = disk.IsProtectedDestination ? "System disk — cannot be a destination" : disk.Bus + " · " + ByteSize.Format(disk.SizeBytes);
    }

    public PhysicalDisk Disk { get; }
    public bool CanSelect { get; }
    public string Reason { get; }
    public string Title => Disk.Model;
    public string PathText => Disk.Id;

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Choose()
    {
        if (CanSelect)
            _select(this);
    }
}

public sealed record StepChip(string Label, bool Current, bool Done)
{
    public string Display => Current ? "● " + Label : Done ? "✓ " + Label : Label;
}
public sealed record PlanLine(string Name, string From, string To, string Mode);

public partial class JobWizardViewModel : ViewModelBase
{
    private readonly ShellViewModel _shell;
    private readonly List<JobStep> _order;
    private bool _suspend;
    private DiskInventory? _inventory;
    private ImageContents? _image;
    private PhysicalDisk? _imageDisk;

    public JobWizardViewModel(ShellViewModel shell, JobKind kind, PhysicalDisk? source)
    {
        _shell = shell;
        Kind = kind;
        Source = source;
        _order = kind switch
        {
            JobKind.Clone => [JobStep.Source, JobStep.Destination, JobStep.Partitions, JobStep.Confirm],
            JobKind.Image => [JobStep.Source, JobStep.Partitions, JobStep.File, JobStep.Confirm],
            _ => [JobStep.File, JobStep.Destination, JobStep.Partitions, JobStep.Confirm],
        };
        Title = kind switch
        {
            JobKind.Clone => "Clone this disk",
            JobKind.Image => "Image this disk",
            _ => "Restore an image",
        };
        if (source != null)
            LoadPartitions(source, null);
        _ = LoadDisksAsync();
    }

    public JobKind Kind { get; }
    public string Title { get; }
    public PhysicalDisk? Source { get; private set; }
    public bool IsSample => _shell.Session.IsSample;
    public ObservableCollection<DestinationChoice> Destinations { get; } = [];
    public ObservableCollection<PartitionChoice> Partitions { get; } = [];
    public ObservableCollection<PlanLine> PlanLines { get; } = [];
    public ObservableCollection<string> Notes { get; } = [];

    [ObservableProperty] public partial int StepIndex { get; set; }
    [ObservableProperty] public partial bool SmartCopy { get; set; } = true;
    [ObservableProperty] public partial bool WholeDisk { get; set; }
    [ObservableProperty] public partial bool VerifyAfter { get; set; }
    [ObservableProperty] public partial bool ExpandLast { get; set; }
    [ObservableProperty] public partial bool AcknowledgeErase { get; set; }
    [ObservableProperty] public partial bool AcknowledgeLive { get; set; }
    [ObservableProperty] public partial string ConfirmationText { get; set; } = "";
    [ObservableProperty] public partial string ImagePath { get; set; } = "";
    [ObservableProperty] public partial string? PlanError { get; set; }
    [ObservableProperty] public partial string? FileError { get; set; }
    [ObservableProperty] public partial string? BusyMessage { get; set; }
    [ObservableProperty] public partial DestinationChoice? SelectedDestination { get; set; }

    public JobStep Current => _order[Math.Clamp(StepIndex, 0, _order.Count - 1)];
    public bool ShowSource => Current == JobStep.Source;
    public bool ShowDestination => Current == JobStep.Destination;
    public bool ShowPartitions => Current == JobStep.Partitions;
    public bool ShowFile => Current == JobStep.File;
    public bool ShowConfirm => Current == JobStep.Confirm;
    public bool ShowBack => StepIndex > 0;
    public bool IsImage => Kind == JobKind.Image;
    public bool IsRestore => Kind == JobKind.Restore;
    public bool IsClone => Kind == JobKind.Clone;
    public string NextLabel => Current == JobStep.Confirm
        ? Kind switch
        {
            JobKind.Image => "Write image",
            JobKind.Restore => "Erase disk and restore",
            _ => "Erase disk and clone",
        }
        : "Next";
    public bool NextIsDanger => Current == JobStep.Confirm && Kind != JobKind.Image;
    public string SourceTitle => Source?.Model ?? "No source selected";
    public string SourceMeta => Source == null ? "" : $"{Source.Id} · {ByteSize.Format(Source.SizeBytes)} · {Source.Bus}";
    public IReadOnlyList<DiskSlice> SourceSlices => Source == null ? [] : SlicesOf(Source);
    public ulong SourceSize => Source?.SizeBytes ?? 0;
    public string ConfirmationTarget => SelectedDestination?.Disk.Id ?? "";
    public bool NeedsLiveAck => !IsRestore && Source != null && (Source.IsSystemDisk || Source.IsBootDisk || Source.Partitions.Any(p => !string.IsNullOrWhiteSpace(p.MountPoint)) || (_inventory?.Mounts.Any(m => string.Equals(m.DiskId, Source.Id, StringComparison.OrdinalIgnoreCase)) ?? false));
    public bool CanChooseWholeDisk => IsClone && Source != null && SelectedDestination != null && Source.SizeBytes == SelectedDestination.Disk.SizeBytes && Source.SectorSize == SelectedDestination.Disk.SectorSize;
    public string WholeDiskHint => CanChooseWholeDisk
        ? "Copy every sector, including the partition table. The destination is the same size."
        : "Whole-disk copy is available only when the destination is exactly the same size. A larger disk uses partition copy.";
    public IReadOnlyList<StepChip> Steps
    {
        get
        {
            var labels = _order.Select(Label).ToList();
            return labels.Select((label, index) => new StepChip(label, index == StepIndex, index < StepIndex)).ToList();
        }
    }

    partial void OnStepIndexChanged(int value) => NotifyStep();
    partial void OnSmartCopyChanged(bool value) => RefreshPlan();
    partial void OnWholeDiskChanged(bool value) => RefreshPlan();
    partial void OnExpandLastChanged(bool value) => RefreshPlan();
    partial void OnVerifyAfterChanged(bool value) => RefreshPlan();
    partial void OnAcknowledgeEraseChanged(bool value) => NextCommand.NotifyCanExecuteChanged();
    partial void OnAcknowledgeLiveChanged(bool value) => NextCommand.NotifyCanExecuteChanged();
    partial void OnConfirmationTextChanged(string value) => NextCommand.NotifyCanExecuteChanged();
    partial void OnImagePathChanged(string value) => NextCommand.NotifyCanExecuteChanged();
    partial void OnSelectedDestinationChanged(DestinationChoice? value)
    {
        OnPropertyChanged(nameof(CanChooseWholeDisk));
        OnPropertyChanged(nameof(WholeDiskHint));
        OnPropertyChanged(nameof(ConfirmationTarget));
        if (!CanChooseWholeDisk)
            WholeDisk = false;
        RefreshPlan();
        NextCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand] private void Back() { if (StepIndex > 0) StepIndex--; }
    [RelayCommand] private void Cancel() => _shell.ShowDisks();

    [RelayCommand]
    private void SelectDestination(DestinationChoice? choice)
    {
        if (choice == null || !choice.CanSelect)
            return;
        foreach (var item in Destinations)
            item.IsSelected = ReferenceEquals(item, choice);
        SelectedDestination = choice;
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (_shell.Dialogs == null)
        {
            FileError = "File browsing is not available.";
            return;
        }

        if (IsRestore)
        {
            var path = await _shell.Dialogs.OpenImageAsync();
            if (string.IsNullOrWhiteSpace(path))
                return;
            ImagePath = path;
            await ReadImageAsync(path);
        }
        else
        {
            var suggested = "lethaldupe-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".ldimg";
            var path = await _shell.Dialogs.SaveImageAsync(suggested);
            if (!string.IsNullOrWhiteSpace(path))
            {
                ImagePath = path.EndsWith(".ldimg", StringComparison.OrdinalIgnoreCase) ? path : path + ".ldimg";
                FileError = null;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanMoveNext))]
    private async Task NextAsync()
    {
        if (Current != JobStep.Confirm)
        {
            StepIndex++;
            if (Current == JobStep.Confirm)
                RefreshPlan();
            return;
        }

        var work = BuildWork();
        if (work == null)
            return;
        _shell.Page = new OperationViewModel(_shell, Title, work);
        await Task.CompletedTask;
    }

    public void RefreshPlan()
    {
        if (_suspend)
            return;
        PlanLines.Clear();
        Notes.Clear();
        PlanError = null;
        if (IsSample)
            Notes.Add("Sample mode. This run writes an in-memory disk, not a device on this computer.");
        if (Source == null || (Kind != JobKind.Image && SelectedDestination == null))
        {
            NextCommand.NotifyCanExecuteChanged();
            return;
        }

        if (NeedsLiveAck)
            Notes.Add(OperatingSystem.IsWindows()
                ? "The source is in use. On Windows, lethaldupe will try a Volume Shadow Copy so the read is closer to a consistent snapshot."
                : "The source is in use. Linux and macOS builds read it live, so a system image can be crash-consistent only.");

        if (Kind == JobKind.Image)
        {
            foreach (var choice in Partitions.Where(p => p.IsSelected))
            {
                PlanLines.Add(new PlanLine(choice.Title, ByteSize.Format(choice.Partition.LengthBytes), "Into the image", SmartCopy && IsNtfs(choice.Partition.FileSystem) ? "Smart" : "Sector by sector"));
            }
        }
        else if (WholeDisk && IsClone)
        {
            PlanLines.Add(new PlanLine("Entire disk", ByteSize.Format(Source.SizeBytes), ByteSize.Format(SelectedDestination!.Disk.SizeBytes), "Sector by sector"));
        }
        else if (SelectedDestination != null)
        {
            var numbers = Partitions.Where(p => p.IsSelected).Select(p => p.Partition.Number).ToList();
            var plan = numbers.Count == 0
                ? null
                : LayoutPlanner.Plan(Source, SelectedDestination.Disk.SizeBytes, SelectedDestination.Disk.SectorSize, numbers, ExpandLast && IsClone || ExpandLast && IsRestore);
            if (plan == null)
                PlanError = "Select at least one partition.";
            else if (!plan.Ok)
                PlanError = plan.Error;
            else
            {
                if (plan.Warning != null)
                    Notes.Add(plan.Warning);
                foreach (var partition in plan.Partitions)
                {
                    var name = partition.Label ?? partition.FileSystem ?? ("Partition " + partition.SourceNumber);
                    PlanLines.Add(new PlanLine(
                        name,
                        ByteSize.Format(partition.SourceLength),
                        ByteSize.Format(partition.DestLength),
                        partition.Expanded ? "Expanded" : SmartCopy && IsNtfs(partition.FileSystem) ? "Smart copy" : "Sector by sector"));
                }

                var mounts = (_inventory?.Mounts ?? []).Where(m => string.Equals(m.DiskId, SelectedDestination.Disk.Id, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.MountPoint)).Select(m => m.MountPoint).ToList();
                if (mounts.Count > 0)
                    Notes.Add("These volumes will be unmounted before the first write: " + string.Join(", ", mounts));
            }
        }

        if (Kind != JobKind.Image && SelectedDestination != null)
            Notes.Add($"Everything on {SelectedDestination.Disk.Id} ({SelectedDestination.Disk.Model}, {ByteSize.Format(SelectedDestination.Disk.SizeBytes)}) will be permanently erased.");
        NextCommand.NotifyCanExecuteChanged();
    }

    private bool CanMoveNext()
    {
        return Current switch
        {
            JobStep.Source => Source != null,
            JobStep.Destination => SelectedDestination is { CanSelect: true },
            JobStep.Partitions => WholeDisk || (Partitions.Any(p => p.IsSelected) && PlanError == null),
            JobStep.File => IsRestore ? _image != null && FileError == null : !string.IsNullOrWhiteSpace(ImagePath),
            JobStep.Confirm => PlanError == null && (IsImage || (AcknowledgeErase && string.Equals(ConfirmationText.Trim(), ConfirmationTarget, StringComparison.Ordinal))) && (!NeedsLiveAck || AcknowledgeLive || IsRestore),
            _ => false,
        };
    }

    private Action<IOperationLog, IProgress<OperationProgress>, CancellationToken>? BuildWork()
    {
        if (Source == null && Kind != JobKind.Restore)
            return null;
        var session = _shell.Session;
        var source = Source;
        var destination = SelectedDestination?.Disk;
        var imagePath = ImagePath;
        var inventory = _inventory;
        var numbers = Partitions.Where(p => p.IsSelected).Select(p => p.Partition.Number).ToList();
        var whole = WholeDisk && IsClone;
        var smart = SmartCopy;
        var verify = VerifyAfter;
        var expand = ExpandLast;
        var live = AcknowledgeLive || !NeedsLiveAck;
        var confirm = ConfirmationText;
        var erase = AcknowledgeErase;
        var imageDisk = _imageDisk;

        return (log, progress, cancellationToken) =>
        {
            if (Kind == JobKind.Image)
            {
                if (source == null)
                    throw new DiskOperationException("Choose a source disk.");
                using var output = File.Create(imagePath);
                IDisposable? cleanup = null;
                var device = session.OpenSource(source, log, out cleanup);
                try
                {
                    DiskImage.Write(output, new ImageWriteRequest
                    {
                        Source = source,
                        SelectedPartitionNumbers = numbers,
                        WholeDisk = false,
                        SmartCopy = smart,
                        AcknowledgeLiveSource = live,
                        Mounts = inventory?.Mounts ?? [],
                        SystemDrive = inventory?.SystemDrive,
                    }, device, log, progress, cancellationToken);
                }
                finally
                {
                    device.Dispose();
                }
            }
            else if (Kind == JobKind.Restore)
            {
                if (destination == null || imageDisk == null)
                    throw new DiskOperationException("Choose an image and a destination disk.");
                EnsureDestinationStillThere(session, destination, inventory, log);
                session.PrepareDestination(destination, inventory?.Mounts ?? [], inventory?.SystemDrive, log);
                using var input = File.OpenRead(imagePath);
                using var device = session.Open(destination, write: true);
                DiskImage.Restore(input, device, new RestoreRequest
                {
                    Destination = destination,
                    SelectedPartitionNumbers = numbers,
                    ExpandLastPartition = expand,
                    Verify = verify,
                    AcknowledgeErase = erase,
                    ConfirmationText = confirm,
                    Mounts = inventory?.Mounts ?? [],
                    SystemDrive = inventory?.SystemDrive,
                }, log, progress, cancellationToken);
            }
            else
            {
                if (source == null || destination == null)
                    throw new DiskOperationException("Choose a source and a destination.");
                EnsureDestinationStillThere(session, destination, inventory, log);
                session.PrepareDestination(destination, inventory?.Mounts ?? [], inventory?.SystemDrive, log);
                IDisposable? cleanup = null;
                var sourceDevice = session.OpenSource(source, log, out cleanup);
                try
                {
                    using var destDevice = session.Open(destination, write: true);
                    CloneWorkflow.Execute(new CloneRequest
                    {
                        Source = source,
                        Destination = destination,
                        SelectedPartitionNumbers = numbers,
                        WholeDisk = whole,
                        SmartCopy = smart,
                        Verify = verify,
                        ExpandLastPartition = expand,
                        AcknowledgeErase = erase,
                        AcknowledgeLiveSource = live,
                        ConfirmationText = confirm,
                        Mounts = inventory?.Mounts ?? [],
                        SystemDrive = inventory?.SystemDrive,
                    }, sourceDevice, destDevice, log, progress, cancellationToken);
                }
                finally
                {
                    sourceDevice.Dispose();
                }
            }
        };
    }

    private static void EnsureDestinationStillThere(IAppSession session, PhysicalDisk destination, DiskInventory? inventory, IOperationLog log)
    {
        var latest = session.TryReread();
        if (latest == null)
        {
            log.Warn("Could not re-read the disk list. Continuing with the disk you confirmed.");
            return;
        }

        var fresh = latest.Disks.FirstOrDefault(disk => DiskIdentity.SameDevice(disk, destination));
        if (fresh == null || !DiskIdentity.SnapshotMatches(destination, fresh))
            throw new DiskOperationException("The destination disk changed after you confirmed it. Refresh the disk list and start again.");
        if (fresh.IsProtectedDestination || MountRules.DiskHostsProtectedMount(fresh.Id, latest.Mounts, latest.SystemDrive ?? inventory?.SystemDrive))
            throw new SafetyException(new SafetyReport([new SafetyIssue(SafetyCode.DestinationIsSystemDisk, fresh.Id + " is the system or boot disk.")]));
    }

    private async Task LoadDisksAsync()
    {
        try
        {
            _inventory = await _shell.Session.LoadAsync(CancellationToken.None);
            Destinations.Clear();
            foreach (var disk in _inventory.Disks)
            {
                if (Source != null && DiskIdentity.SameDevice(disk, Source))
                    continue;
                Destinations.Add(new DestinationChoice(disk, SelectDestination));
            }

            if (Source != null)
            {
                var fresh = _inventory.Disks.FirstOrDefault(disk => DiskIdentity.SameDevice(disk, Source));
                if (fresh != null)
                {
                    Source = fresh;
                    LoadPartitions(fresh, Partitions.Where(p => p.IsSelected).Select(p => p.Partition.Number).ToHashSet());
                }
            }

            OnPropertyChanged(nameof(NeedsLiveAck));
            RefreshPlan();
        }
        catch (Exception ex)
        {
            PlanError = ex.Message;
        }
    }

    private async Task ReadImageAsync(string path)
    {
        BusyMessage = "Reading the image header…";
        FileError = null;
        try
        {
            var contents = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return DiskImage.Read(stream);
            });
            _image = contents;
            _imageDisk = new PhysicalDisk
            {
                Id = "image",
                DevicePath = path,
                Model = contents.SourceName,
                SizeBytes = contents.DiskSize,
                SectorSize = contents.SectorSize,
                Bus = "Image",
                IsRemovable = false,
                IsSystemDisk = false,
                IsBootDisk = false,
                TableStyle = contents.TableStyle,
                Partitions = contents.Partitions.Select(p => new DiskPartition
                {
                    Number = p.Number,
                    OffsetBytes = p.Offset,
                    LengthBytes = p.Length,
                    Label = p.Label,
                    MountPoint = p.MountPoint,
                    FileSystem = p.FileSystem,
                    UsedBytes = p.UsedBytes,
                    Kind = p.Kind,
                }).ToList(),
            };
            Source = _imageDisk;
            LoadPartitions(_imageDisk, null);
            OnPropertyChanged(nameof(SourceTitle));
            OnPropertyChanged(nameof(SourceMeta));
            OnPropertyChanged(nameof(SourceSlices));
            Notes.Clear();
            Notes.Add($"{contents.SourceName} · {ByteSize.Format(contents.DiskSize)} · created {contents.Created.ToLocalTime():g} · {(contents.Smart ? "smart" : "sector")} image");
            if (contents.WholeDisk)
                Notes.Add("This is a whole-disk image. The destination must be the same size.");
        }
        catch (Exception ex)
        {
            _image = null;
            _imageDisk = null;
            FileError = ex.Message;
        }
        finally
        {
            BusyMessage = null;
            NextCommand.NotifyCanExecuteChanged();
        }
    }

    private void LoadPartitions(PhysicalDisk disk, HashSet<int>? previouslySelected)
    {
        _suspend = true;
        Partitions.Clear();
        foreach (var partition in disk.Partitions.OrderBy(p => p.OffsetBytes))
        {
            var choice = new PartitionChoice(this, partition) { IsSelected = previouslySelected?.Contains(partition.Number) ?? true };
            Partitions.Add(choice);
        }

        _suspend = false;

        OnPropertyChanged(nameof(SourceTitle));
        OnPropertyChanged(nameof(SourceMeta));
        OnPropertyChanged(nameof(SourceSlices));
        OnPropertyChanged(nameof(SourceSize));
    }

    private void NotifyStep()
    {
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(ShowSource));
        OnPropertyChanged(nameof(ShowDestination));
        OnPropertyChanged(nameof(ShowPartitions));
        OnPropertyChanged(nameof(ShowFile));
        OnPropertyChanged(nameof(ShowConfirm));
        OnPropertyChanged(nameof(ShowBack));
        OnPropertyChanged(nameof(NextLabel));
        OnPropertyChanged(nameof(NextIsDanger));
        OnPropertyChanged(nameof(Steps));
        NextCommand.NotifyCanExecuteChanged();
    }

    private static string Label(JobStep step) => step switch
    {
        JobStep.Source => "Source",
        JobStep.Destination => "Destination",
        JobStep.Partitions => "Partitions",
        JobStep.File => "Image file",
        _ => "Confirm",
    };

    private static IReadOnlyList<DiskSlice> SlicesOf(PhysicalDisk disk)
    {
        var index = 0;
        return disk.Partitions.Select(partition => new DiskSlice
        {
            Label = partition.DisplayName,
            Detail = partition.DisplayName,
            Offset = partition.OffsetBytes,
            Length = partition.LengthBytes,
            Used = partition.UsedBytes,
            ColorIndex = index++,
        }).ToList();
    }

    private static bool IsNtfs(string? fileSystem) => string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);
}

public partial class OperationViewModel : ViewModelBase
{
    private readonly ShellViewModel _shell;
    private readonly Action<IOperationLog, IProgress<OperationProgress>, CancellationToken> _work;
    private readonly CancellationTokenSource _cancel = new();
    private readonly string _logPath;

    public OperationViewModel(ShellViewModel shell, string title, Action<IOperationLog, IProgress<OperationProgress>, CancellationToken> work)
    {
        _shell = shell;
        _work = work;
        Title = title;
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "lethaldupe", "logs");
        Directory.CreateDirectory(directory);
        _logPath = Path.Combine(directory, "lethaldupe-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
        LogLines.Add(DateTime.Now.ToString("HH:mm:ss") + "  Log file: " + _logPath);
        Dispatcher.UIThread.Post(() => _ = RunAsync());
    }

    public string Title { get; }
    public ObservableCollection<string> LogLines { get; } = [];

    [ObservableProperty] public partial double Fraction { get; set; }
    [ObservableProperty] public partial string Stage { get; set; } = "Starting";
    [ObservableProperty] public partial string Speed { get; set; } = "—";
    [ObservableProperty] public partial string Copied { get; set; } = "0 B";
    [ObservableProperty] public partial string ElapsedText { get; set; } = "0:00";
    [ObservableProperty] public partial string RemainingText { get; set; } = "Estimating…";
    [ObservableProperty] public partial bool IsRunning { get; set; } = true;
    [ObservableProperty] public partial bool Succeeded { get; set; }
    [ObservableProperty] public partial string Result { get; set; } = "";
    public bool ShowFailure => !IsRunning && !Succeeded;
    public string LogPath => _logPath;

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(ShowFailure));
    partial void OnSucceededChanged(bool value) => OnPropertyChanged(nameof(ShowFailure));

    [RelayCommand]
    private void Cancel()
    {
        if (IsRunning)
        {
            _cancel.Cancel();
            Append("Cancel requested. The current chunk will finish, then the copy stops.");
        }
    }

    [RelayCommand]
    private void Close() => _shell.ShowDisks();

    private async Task RunAsync()
    {
        _shell.IsBusy = true;
        var writer = new StreamWriter(new FileStream(_logPath, FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        var log = new UiLog(line =>
        {
            writer.WriteLine(line);
            Dispatcher.UIThread.Post(() => Append(line));
        });
        var progress = new Progress<OperationProgress>(value =>
        {
            Fraction = value.Fraction;
            Stage = value.Stage;
            Speed = ByteSize.FormatRate(value.BytesPerSecond);
            Copied = ByteSize.Format(value.BytesDone) + " / " + ByteSize.Format(value.BytesTotal);
            ElapsedText = ByteSize.FormatDuration(value.Elapsed);
            RemainingText = value.Remaining is { } remaining ? ByteSize.FormatDuration(remaining) + " left" : "Estimating…";
        });
        try
        {
            await Task.Run(() => _work(log, progress, _cancel.Token), _cancel.Token);
            Succeeded = true;
            Result = "Finished.";
            Stage = "Finished";
            Fraction = 1;
        }
        catch (OperationCanceledException)
        {
            Result = "Cancelled. The destination is incomplete and should be treated as erased.";
            log.Error(Result);
        }
        catch (Exception ex)
        {
            Result = ex.Message;
            log.Error(ex.Message);
        }
        finally
        {
            IsRunning = false;
            _shell.IsBusy = false;
            await writer.DisposeAsync();
        }
    }

    private void Append(string line)
    {
        LogLines.Add(line);
        while (LogLines.Count > 4000)
            LogLines.RemoveAt(0);
    }

    private sealed class UiLog(Action<string> write) : IOperationLog
    {
        public void Info(string message) => write(Stamp(message));
        public void Warn(string message) => write(Stamp("Warning: " + message));
        public void Error(string message) => write(Stamp("Error: " + message));
        private static string Stamp(string message) => DateTime.Now.ToString("HH:mm:ss") + "  " + message;
    }
}
