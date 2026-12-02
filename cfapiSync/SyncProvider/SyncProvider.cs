using Styletronix.CloudSyncProvider;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using Vanara.Extensions;
using Vanara.PInvoke;
using Windows.Storage.Provider;
using static Styletronix.CloudFilterApi;
using static Styletronix.CloudFilterApi.SafeHandlers;
using static Vanara.PInvoke.CldApi;
using static Vanara.PInvoke.Shell32;

public partial class SyncProvider : IDisposable
{
    private bool _isConnected;

    private CancellationTokenSource ChangedDataCancellationTokenSource;
    private CancellationTokenSource GlobalShutDownTokenSource = new();
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim syncGate = new(1, 1);
    private readonly SemaphoreSlim retryGate = new(1, 1);
    private readonly SyncContext SyncContext;

    private readonly int chunkSize = 1024 * 1024 * 2; // 2MB chunkSize for File Download / Upload
    private readonly int optionalChunkSizeFaktor = 2; // If optional Offset is supplied, Prefetch x times of chunkSize
    private readonly int optionalChunkSize; // optionalChunkSize = chunkSize * optionalChunkSizeFaktor
    private readonly int stackSize = 1024 * 512; // Buffer size for P/Invoke Call to CFExecute max 1 MB
    private readonly TimeSpan FailedQueueTimerInterval = TimeSpan.FromSeconds(30); // Retry interval for failed files.
    private readonly TimeSpan LocalSyncTimerInterval = TimeSpan.FromMinutes(30); // Interval for local file change checks if FileWatcher missed changes.
    private readonly string[] fileExclusions = new string[] { @".*\\Thumbs\.db", @".*\\Desktop\.ini", @".*\.tmp", @".*Recycle\.Bin.*", @".*\~.*" }; // Files which are not synced. (RegEx)

    private bool disposedValue;
    private CancellationToken GlobalShutDownToken => GlobalShutDownTokenSource.Token;
    private readonly Timer FailedQueueTimer;
    private Timer LocalSyncTimer;

    public event EventHandler<int> QueuedItemsCountChanged;
    public event EventHandler<int> FailedDataQueueChanged;

    public SyncProvider(SyncProviderParameters parameter)
    {
        SyncContext = new()
        {
            LocalRootFolder = parameter.LocalDataPath,
            LocalRootFolderNormalized = parameter.LocalDataPath.Remove(0, 2),
            ServerProvider = parameter.ServerProvider,
            SyncProviderParameter = parameter,
            SyncProvider = this
        };
        SyncContext.ServerProvider.SyncContext = SyncContext;

        optionalChunkSize = optionalChunkSizeFaktor * chunkSize;

        SyncContext.ServerProvider.ServerProviderStateChanged += ServerProvider_ServerProviderStateChanged;
        SyncContext.ServerProvider.FileChanged += ServerProvider_FileChanged;

        FailedQueueTimer = new(FailedQueueTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
        LocalSyncTimer = new(LocalSyncTimerCallback, null, Timeout.Infinite, Timeout.Infinite);

        InitializeSessionQueues();
    }

    private void InitializeSessionQueues()
    {
        CancellationToken token = GlobalShutDownToken;
        RemoteChangesQueue = new(ProcessRemoteFileChanged, new ExecutionDataflowBlockOptions { CancellationToken = token });
        DeleteQueue = new(DeleteConfirmedFileAsync, new ExecutionDataflowBlockOptions { CancellationToken = token });
        RenameQueue = new(_ => ApplyConfirmedRenamesAsync(), new ExecutionDataflowBlockOptions { CancellationToken = token });
        fileRangeManager = new();
        FetchDataWorkerThread = FetchDataWorker();
    }

    private async void FailedQueueTimerCallback(object state)
    {
        CancellationToken token = GlobalShutDownToken;
        if (token.IsCancellationRequested || SyncContext.ServerProvider.Status != ServerProviderStatus.Connected ||
            !retryGate.Wait(0))
            return;

        try
        {
            if (!confirmedLocalRenames.IsEmpty)
                RenameQueue.Post(true);

            foreach (DeleteAction delete in confirmedLocalDeletes.Values)
                DeleteQueue.Post(delete);

            foreach (var item in FailedDataQueue.ToArray())
            {
                if (token.IsCancellationRequested)
                    break;
                if (item.Value.NextTry > DateTime.Now)
                    continue;

                if (await ProcessFileChanged(item.Key, item.Value.SyncMode) &&
                    ((ICollection<KeyValuePair<string, FailedData>>)FailedDataQueue).Remove(item))
                {
                    FailedDataQueueChanged?.Invoke(this, FailedDataQueue.Count());
                }
            }
        }
        finally
        {
            retryGate.Release();
        }
    }
    private async void LocalSyncTimerCallback(object state)
    {
        if (SyncContext.ServerProvider.Status != ServerProviderStatus.Connected)
            return;

        LocalSyncTimer.Change(Timeout.Infinite, Timeout.Infinite);
        try
        {
            await SyncDataAsync(SyncMode.Local, GlobalShutDownToken);
        }
        catch (Exception ex)
        {
            Styletronix.Debug.LogException(ex);
        }
        finally
        {
            if (!GlobalShutDownToken.IsCancellationRequested)
                LocalSyncTimer.Change(LocalSyncTimerInterval, LocalSyncTimerInterval);
        }
    }

    public string GetSyncRootID()
    {
        string syncRootID = SyncContext.SyncProviderParameter.ProviderInfo.ProviderId.ToString();
        syncRootID += @"!";
        syncRootID += System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
        syncRootID += @"!";
        syncRootID += SyncContext.LocalRootFolder.GetHashCode(); // Provider Account -> Used Hash of LocalPath asuming that no Account would be synchronized to the same Folder.
        return syncRootID;
    }
    internal static bool FileOrDirectoryExists(string name)
    {
        return (Directory.Exists(name) || File.Exists(name));
    }
    public Task Register() => RegisterAsync(StorageProviderHydrationPolicyModifier.AutoDehydrationAllowed);

    private async Task RegisterAsync(StorageProviderHydrationPolicyModifier hydrationModifiers)
    {
        if (StorageProviderSyncRootManager.IsSupported() == false)
        {
            Styletronix.Debug.WriteLine("OS not supported!", System.Diagnostics.TraceLevel.Error);
            throw new NotSupportedException();
        }

        Windows.Storage.StorageFolder path = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(SyncContext.LocalRootFolder);

        StorageProviderSyncRootInfo SyncRootInfo = new()
        {
            Id = GetSyncRootID(),
            AllowPinning = true,
            DisplayNameResource = SyncContext.SyncProviderParameter.ProviderInfo.ProviderName,
            HardlinkPolicy = StorageProviderHardlinkPolicy.None,
            HydrationPolicy = StorageProviderHydrationPolicy.Partial,

            HydrationPolicyModifier = hydrationModifiers,

            InSyncPolicy = StorageProviderInSyncPolicy.FileLastWriteTime,
            Path = path,
            PopulationPolicy = StorageProviderPopulationPolicy.Full,
            ProtectionMode = StorageProviderProtectionMode.Unknown,
            ProviderId = SyncContext.SyncProviderParameter.ProviderInfo.ProviderId,
            Version = SyncContext.SyncProviderParameter.ProviderInfo.ProviderVersion,
            IconResource = @"C:\WINDOWS\system32\imageres.dll,-1043",
            ShowSiblingsAsGroup = false,
            RecycleBinUri = null,
            Context = Windows.Security.Cryptography.CryptographicBuffer.ConvertStringToBinary(GetSyncRootID(), Windows.Security.Cryptography.BinaryStringEncoding.Utf8)
        };
        SyncRootInfo.StorageProviderItemPropertyDefinitions.Add(new StorageProviderItemPropertyDefinition() { DisplayNameResource = "Beschreibung", Id = 0 });

        StorageProviderSyncRootManager.Register(SyncRootInfo);

        await Task.Delay(1000);

        #region "Old Implementation"
        //unsafe {
        //fixed (char* ProviderName = this.ProviderName.ToCharArray(), ProviderVersion = this.ProviderVersion.ToCharArray())
        //{
        //    fixed (void* SyncRootIdentity = this.SyncContext.LocalRootFolder)
        //    {
        //        var Registration = new CF_SYNC_REGISTRATION()
        //        {
        //            ProviderId = this.ProviderId,
        //            ProviderName = ProviderName,
        //            ProviderVersion = ProviderVersion,
        //            SyncRootIdentity = SyncRootIdentity,
        //            SyncRootIdentityLength = (uint)(System.Runtime.InteropServices.Marshal.SystemDefaultCharSize * this.SyncContext.LocalRootFolder.Length)
        //        };
        //        Registration.StructSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(Registration);

        //        var Policies = new CF_SYNC_POLICIES
        //        {
        //            HardLink = CF_HARDLINK_POLICY.CF_HARDLINK_POLICY_NONE,
        //            Hydration = new CF_HYDRATION_POLICY()
        //            {
        //                Primary = new CF_HYDRATION_POLICY_PRIMARY_USHORT() { us = (ushort)CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PARTIAL },
        //                Modifier = new CF_HYDRATION_POLICY_MODIFIER_USHORT()
        //                {
        //                    us = (ushort)(
        //                CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_AUTO_DEHYDRATION_ALLOWED |
        //                CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED)
        //                }
        //            },
        //            InSync = CF_INSYNC_POLICY.CF_INSYNC_POLICY_TRACK_ALL,
        //            Population = new CF_POPULATION_POLICY
        //            {
        //                Primary = new CF_POPULATION_POLICY_PRIMARY_USHORT() { us = (ushort)CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_PARTIAL },
        //                Modifier = new CF_POPULATION_POLICY_MODIFIER_USHORT() { us = (ushort)CF_POPULATION_POLICY_MODIFIER.CF_POPULATION_POLICY_MODIFIER_NONE }
        //            }
        //        };
        //        Policies.StructSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(Policies);

        //        var ret = PInvoke.CfRegisterSyncRoot(this.SyncContext.LocalRootFolder, Registration, Policies, CF_REGISTER_FLAGS.CF_REGISTER_FLAG_UPDATE);
        //        ret.ThrowOnFailure();
        //    }
        //}
        //}

        // Not required anymore.... Will automatically added  during StorageProviderSyncRootManager.Register
        // Add to Explorer
        //try
        //{
        //    Microsoft.Win32.RegistryKey CLSIDkey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\CLSID", true).CreateSubKey(this.SyncContext.SyncProviderParameter.ProviderInfo.CLSID, true);
        //    CLSIDkey.SetValue("", this.SyncContext.SyncProviderParameter.ProviderInfo.ProviderName, Microsoft.Win32.RegistryValueKind.String);
        //    CLSIDkey.SetValue(@"System.IsPinnedToNameSpaceTree", 1, Microsoft.Win32.RegistryValueKind.DWord);

        //    CLSIDkey.CreateSubKey("DefaultIcon", true).SetValue("", @"C:\WINDOWS\system32\imageres.dll,-1043", Microsoft.Win32.RegistryValueKind.ExpandString);
        //    CLSIDkey.CreateSubKey("InProcServer32", true).SetValue("", @"C:\WINDOWS\system32\shell32.dll", Microsoft.Win32.RegistryValueKind.ExpandString);

        //    Microsoft.Win32.RegistryKey InstanceKey = CLSIDkey.CreateSubKey("Instance", true);
        //    InstanceKey.SetValue("CLSID", @"{0E5AAE11-A475-4c5b-AB00-C66DE400274E} ", Microsoft.Win32.RegistryValueKind.String);

        //    Microsoft.Win32.RegistryKey InitPropertyBagKey = InstanceKey.CreateSubKey(@"InitPropertyBag", true);
        //    InitPropertyBagKey.SetValue("TargetFolderPath", this.SyncContext.LocalRootFolder, Microsoft.Win32.RegistryValueKind.ExpandString);
        //    InitPropertyBagKey.SetValue("Attributes", 17, Microsoft.Win32.RegistryValueKind.DWord);

        //    Microsoft.Win32.RegistryKey ShellFolderKey = CLSIDkey.CreateSubKey(@"ShellFolder", true);
        //    ShellFolderKey.SetValue("Attributes", unchecked((int)0xF080004D), Microsoft.Win32.RegistryValueKind.DWord);
        //    ShellFolderKey.SetValue("FolderValueFlags", 40, Microsoft.Win32.RegistryValueKind.DWord);

        //    Microsoft.Win32.RegistryKey NameSpacekey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace", true).CreateSubKey(this.SyncContext.SyncProviderParameter.ProviderInfo.CLSID, true);
        //    NameSpacekey.SetValue("", this.SyncContext.SyncProviderParameter.ProviderInfo.ProviderName, Microsoft.Win32.RegistryValueKind.String);

        //    Microsoft.Win32.RegistryKey NewStartPanelkey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", true);
        //    NewStartPanelkey.SetValue(this.SyncContext.SyncProviderParameter.ProviderInfo.CLSID, 1, Microsoft.Win32.RegistryValueKind.DWord);
        //}
        //catch (Exception ex)
        //{
        //    Styletronix.Debug.WriteLine(ex.Message);
        //}
        #endregion
    }
    public string GetSyncRootManagerRegistryKeyHKLM()
    {
        return @"Software\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\" + GetSyncRootID();
    }
    public string GetNamespaceCLSID()
    {
        return (string)Microsoft.Win32.Registry.LocalMachine.OpenSubKey(GetSyncRootManagerRegistryKeyHKLM(), false).GetValue("NamespaceCLSID");
    }
    public string GetSyncRootManagerNameSpaceRegistryKeyHKCU()
    {
        return @"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\" + GetNamespaceCLSID();
    }

    public async Task Unregister()
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            MaintenanceInProgress = true;
            StorageProviderSyncRootManager.Unregister(GetSyncRootID());
            Styletronix.Debug.WriteLine("Unregister completed", System.Diagnostics.TraceLevel.Info);
        }
        finally
        {
            MaintenanceInProgress = false;
            lifecycleGate.Release();
        }
    }

    public Task SyncDataAsync(SyncMode syncMode)
    {
        return SyncDataAsync(syncMode, "", GlobalShutDownToken);
    }
    public Task SyncDataAsync(SyncMode syncMode, string relativePath)
    {
        return SyncDataAsync(syncMode, relativePath, GlobalShutDownToken);
    }
    public Task SyncDataAsync(SyncMode syncMode, CancellationToken ctx)
    {
        return SyncDataAsync(syncMode, "", ctx);
    }
    //public async Task SyncDataAsync(SyncMode syncMode, string relativePath, CancellationToken ctx)
    //{
    //    switch (syncMode)
    //    {
    //        case SyncMode.Local:
    //            CfUpdateSyncProviderStatus(SyncContext.ConnectionKey, CF_SYNC_PROVIDER_STATUS.CF_PROVIDER_STATUS_SYNC_INCREMENTAL);
    //            break;

    //        case SyncMode.Full:
    //            CfUpdateSyncProviderStatus(SyncContext.ConnectionKey, CF_SYNC_PROVIDER_STATUS.CF_PROVIDER_STATUS_SYNC_FULL);
    //            break;
    //    }

    //    try
    //    {
    //        await Task.Factory.StartNew(async () =>
    //                {
    //                    if (relativePath.Length > 0) relativePath = "\\" + relativePath;

    //                    await FindLocalChangedDataRecursive(SyncContext.LocalRootFolder + relativePath, ctx, syncMode).ConfigureAwait(false);
    //                }, ctx, TaskCreationOptions.LongRunning | TaskCreationOptions.RunContinuationsAsynchronously, TaskScheduler.Default);
    //    }
    //    finally
    //    {
    //        CfUpdateSyncProviderStatus(SyncContext.ConnectionKey, CF_SYNC_PROVIDER_STATUS.CF_PROVIDER_STATUS_IDLE);
    //    }
    //}


    public async Task SyncDataAsync(SyncMode syncMode, string relativePath, CancellationToken ctx)
    {
        CancellationToken shutdownToken = GlobalShutDownToken;
        if (MaintenanceInProgress || shutdownToken.IsCancellationRequested || !syncGate.Wait(0))
            return;

        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ctx, shutdownToken);
            CancellationToken token = cancellation.Token;
            token.ThrowIfCancellationRequested();
            string fullPath = GetLocalFullPath(relativePath);

            CfUpdateSyncProviderStatus(SyncContext.ConnectionKey, CF_SYNC_PROVIDER_STATUS.CF_PROVIDER_STATUS_SYNC_INCREMENTAL);
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                LocalChangedDataQueue.Reset();
                if (syncMode == SyncMode.Full)
                    RemoteChangedDataQueue.Reset();
            }

            await Task.Run(() => SyncDataAsyncRecursive(fullPath, token, syncMode), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctx.IsCancellationRequested || shutdownToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Styletronix.Debug.LogException(ex);
        }
        finally
        {
            if (!shutdownToken.IsCancellationRequested)
                CfUpdateSyncProviderStatus(SyncContext.ConnectionKey, CF_SYNC_PROVIDER_STATUS.CF_PROVIDER_STATUS_IDLE);
            syncGate.Release();
        }
    }

    internal async Task<GenericResult<List<Placeholder>>> GetServerFileListAsync(string relativePath, CancellationToken cancellationToken)
    {
        Styletronix.Debug.WriteLine("GetServerFileListAsync: " + relativePath, System.Diagnostics.TraceLevel.Verbose);

        if (IsRenamePendingFor(relativePath))
            return new GenericResult<List<Placeholder>> { Status = NtStatus.STATUS_CLOUD_FILE_IN_USE };

        GenericResult<List<Placeholder>> completionStatus = new();
        completionStatus.Data = new List<Placeholder>();

        using IFileListAsync fileList = SyncContext.ServerProvider.GetNewFileList();
        GenericResult result = await fileList.OpenAsync(relativePath, cancellationToken);
        if (!result.Succeeded)
        {
            completionStatus.Status = result.Status;
            return completionStatus;
        }

        GetNextResult getNextResult = await fileList.GetNextAsync();
        while (getNextResult.Succeeded && !cancellationToken.IsCancellationRequested)
        {
            string relativeFileName = relativePath + "\\" + getNextResult.Placeholder.RelativeFileName;

            if (!IsExcludedFile(relativeFileName) && !getNextResult.Placeholder.FileAttributes.HasFlag(FileAttributes.System))
            {
                completionStatus.Data.Add(getNextResult.Placeholder);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            getNextResult = await fileList.GetNextAsync();
        };

        GenericResult closeResult = await fileList.CloseAsync();
        cancellationToken.ThrowIfCancellationRequested();

        GenericResult finalResult = getNextResult.Status == NtStatus.STATUS_NO_MORE_FILES
            ? closeResult
            : getNextResult;
        if (!finalResult.Succeeded)
        {
            completionStatus.Status = finalResult.Status == NtStatus.STATUS_NOT_A_CLOUD_FILE
                ? NtStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL
                : finalResult.Status;
            completionStatus.Message = $"{finalResult.Status}: {finalResult.Message}";
            completionStatus.Data.Clear();
        }

        Styletronix.Debug.WriteLine("GetServerFileListAsync Completed: " + relativePath, System.Diagnostics.TraceLevel.Verbose);
        return completionStatus;
    }
    internal List<Placeholder> GetLocalFileList(string absolutePath, CancellationToken cancellationToken)
    {
        Styletronix.Debug.WriteLine("GetLocalFileList: " + absolutePath, System.Diagnostics.TraceLevel.Verbose);

        List<Placeholder> localPlaceholders = new();
        DirectoryInfo directory = new(absolutePath);

        foreach (FileSystemInfo fileSystemInfo in directory.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(fileSystemInfo.Name, SyncProviderUtils.RecycleDirectoryName, StringComparison.OrdinalIgnoreCase))
                continue;

            localPlaceholders.Add(new Placeholder(fileSystemInfo));
        }

        Styletronix.Debug.WriteLine("GetLocalFileList Completed: " + absolutePath, System.Diagnostics.TraceLevel.Verbose);
        return localPlaceholders;
    }

    public class SyncDataParam
    {
        public string Folder;
        public SyncMode SyncMode;
        public CancellationToken Ctx;
    }


    private async Task<bool> SyncDataAsyncRecursive(string folder, CancellationToken ctx, SyncMode syncMode)
    {
        Styletronix.Debug.WriteLine("SyncDataAsyncRecursive SyncMode " + syncMode.ToString() + " : " + folder, System.Diagnostics.TraceLevel.Info);

        string relativeFolder = GetRelativePath(folder);
        bool anyFileHydrated = false;
        List<Placeholder> remotePlaceholderes;

        using ExtendedPlaceholderState localFolderPlaceholder = new(folder);
        bool isExcludedFile = IsExcludedFile(folder, localFolderPlaceholder.Attributes);

        // Get Filelist from Server on FullSync
        if (syncMode >= SyncMode.Full && !isExcludedFile)
        {
            GenericResult<List<Placeholder>> getServerFileListResult = await GetServerFileListAsync(relativeFolder, ctx);
            if (getServerFileListResult.Status != NtStatus.STATUS_NOT_A_CLOUD_FILE)
            {
                getServerFileListResult.ThrowOnFailure();
            }

            remotePlaceholderes = getServerFileListResult.Data;
        }
        else
        {
            remotePlaceholderes = new();
        }

        if (isExcludedFile)
        {
            localFolderPlaceholder.ConvertToPlaceholder(true);
            localFolderPlaceholder.SetPinState(CF_PIN_STATE.CF_PIN_STATE_EXCLUDED);
            localFolderPlaceholder.SetInSyncState(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC);
        }

        using Kernel32.SafeSearchHandle findHandle = Kernel32.FindFirstFile(@"\\?\" + folder + @"\*", out WIN32_FIND_DATA findData);
        bool fileFound = (findHandle.IsInvalid == false);
        using AutoDisposeList<ExtendedPlaceholderState> localPlaceholders = new();

        //List<Task> taskList = new();

        // Check existing local placeholders
        while (fileFound)
        {
            ctx.ThrowIfCancellationRequested();
            if (findData.cFileName != "." && findData.cFileName != ".." &&
                !string.Equals(findData.cFileName, SyncProviderUtils.RecycleDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                string entryRelativePath = Path.Combine(relativeFolder, findData.cFileName);
                if (IsRenamePendingFor(entryRelativePath))
                {
                    anyFileHydrated = true;
                    fileFound = Kernel32.FindNextFile(findHandle, out findData);
                    continue;
                }

                string fullFilePath = GetLocalFullPath(entryRelativePath);
                ExtendedPlaceholderState localPlaceholder = new(findData, folder);
                localPlaceholders.Add(localPlaceholder);

                Placeholder remotePlaceholder = (from a in remotePlaceholderes where string.Equals(a.RelativeFileName, findData.cFileName, StringComparison.CurrentCultureIgnoreCase) select a).FirstOrDefault();

                if (localPlaceholder.IsDirectory)
                {
                    if (localPlaceholder.IsPlaceholder)
                    {
                        if (!localPlaceholder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL) ||
                            !localPlaceholder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC) ||
                            isExcludedFile ||
                            localPlaceholder.PlaceholderInfoStandard.PinState == CF_PIN_STATE.CF_PIN_STATE_PINNED)
                        {
                            if (await SyncDataAsyncRecursive(fullFilePath, ctx, syncMode))
                                anyFileHydrated = true;
                        }
                        else
                        {
                            localPlaceholder.SetInSyncState(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC);
                            // Ignore Directorys which will trigger FETCH_PLACEHOLDER
                        }
                    }
                    else
                    {
                        DynamicServerPlaceholder serverDirectory = syncMode == SyncMode.Full
                            ? (DynamicServerPlaceholder)remotePlaceholder
                            : new DynamicServerPlaceholder(GetRelativePath(fullFilePath), true, SyncContext);
                        await TryProcessScannedEntryAsync(fullFilePath, localPlaceholder, serverDirectory, syncMode, ctx);

                        if (await SyncDataAsyncRecursive(fullFilePath, ctx, syncMode))
                            anyFileHydrated = true;
                    }
                }
                else
                {
                    DynamicServerPlaceholder dynPlaceholder;
                    if (syncMode == SyncMode.Full)
                    {
                        dynPlaceholder = (DynamicServerPlaceholder)remotePlaceholder;
                    }
                    else
                    {
                        dynPlaceholder = new DynamicServerPlaceholder(GetRelativePath(fullFilePath), localPlaceholder.IsDirectory, this.SyncContext);
                    }
                    await TryProcessScannedEntryAsync(fullFilePath, localPlaceholder, dynPlaceholder, syncMode, ctx);
                }

                if (!localPlaceholder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC) || !localPlaceholder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL) || localPlaceholder.PlaceholderInfoStandard.OnDiskDataSize > 0)
                    anyFileHydrated = true;

            }

            ctx.ThrowIfCancellationRequested();
            fileFound = Kernel32.FindNextFile(findHandle, out findData);
        }

        //await Task.WhenAll(taskList.ToArray());

        foreach (ExtendedPlaceholderState lpl in localPlaceholders)
        {
            if (!lpl.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC) || !lpl.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL) || lpl.PlaceholderInfoStandard.OnDiskDataSize > 0)
            {
                anyFileHydrated = true;
                break;
            }
        }

        // Add missing local Placeholders
        foreach (Placeholder remotePlaceholder in remotePlaceholderes)
        {
            ctx.ThrowIfCancellationRequested();
            string entryRelativePath = Path.Combine(relativeFolder, remotePlaceholder.RelativeFileName);
            if (confirmedLocalDeletes.ContainsKey(entryRelativePath) || IsRenamePendingFor(entryRelativePath))
                continue;

            string fullFilePath = GetLocalFullPath(entryRelativePath);
            if ((from a in localPlaceholders where string.Equals(a.FullPath, fullFilePath, StringComparison.CurrentCultureIgnoreCase) select a).Any() == false)
            {
                CF_PLACEHOLDER_CREATE_INFO[] placeholders = { CreatePlaceholderInfo(remotePlaceholder, Guid.NewGuid().ToString()) };
                HRESULT result = CfCreatePlaceholders(folder, placeholders, 1, CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, out uint entriesProcessed);
                if (!result.Succeeded || entriesProcessed != 1 || !placeholders[0].Result.Succeeded)
                {
                    if (localFolderPlaceholder.IsPlaceholder)
                        localFolderPlaceholder.SetInSyncState(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_NOT_IN_SYNC).ThrowOnFailure();

                    result.ThrowIfFailed();
                    if (entriesProcessed != 1)
                        throw new IOException("Windows did not process the placeholder: " + fullFilePath);

                    placeholders[0].Result.ThrowIfFailed();
                }
            }
        }

        if (syncMode == SyncMode.Full)
        {
            if (localFolderPlaceholder.IsPlaceholder)
                localFolderPlaceholder.SetInSyncState(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC).ThrowOnFailure();

            if (!anyFileHydrated && !isExcludedFile && localFolderPlaceholder.PlaceholderInfoStandard.PinState != CF_PIN_STATE.CF_PIN_STATE_PINNED)
            {
                localFolderPlaceholder.EnableOnDemandPopulation();
            }
            else
            {
                localFolderPlaceholder.DisableOnDemandPopulation();
            }
        }
        //else
        //{
        //    if (!anyFileHydrated && !isExcludedFile && localFolderPlaceholder.PlaceholderInfoStandard.PinState != CF_PIN_STATE.CF_PIN_STATE_PINNED)
        //        localFolderPlaceholder.EnableOnDemandPopulation();
        //}

        return anyFileHydrated;
    }

    public async Task Start()
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isConnected)
                return;

            if (GlobalShutDownToken.IsCancellationRequested)
            {
                GlobalShutDownTokenSource = new();
                LocalChangedDataQueue = new();
                RemoteChangedDataQueue = new();
                InitializeSessionQueues();
            }

            try
            {
                await StartCoreAsync().ConfigureAwait(false);
            }
            catch
            {
                await StopCoreAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private async Task StartCoreAsync()
    {
        if (Directory.Exists(SyncContext.LocalRootFolder) == false)
        {
            Directory.CreateDirectory(SyncContext.LocalRootFolder);
        }

        Styletronix.Debug.WriteLine("Register", System.Diagnostics.TraceLevel.Info);

        var registration = StorageProviderSyncRootManager.GetCurrentSyncRoots().FirstOrDefault(root => root.Id == GetSyncRootID());
        if (registration == null)
            await Register().ConfigureAwait(false);
        else if (registration.HydrationPolicyModifier.HasFlag(StorageProviderHydrationPolicyModifier.StreamingAllowed))
        {
            registration.HydrationPolicyModifier &= ~StorageProviderHydrationPolicyModifier.StreamingAllowed;
            StorageProviderSyncRootManager.Register(registration);
            Styletronix.Debug.WriteLine("Updated the existing sync root to persist hydrated data.");
        }

        Styletronix.Debug.WriteLine("Connect", System.Diagnostics.TraceLevel.Info);

        _callbackMappings = new CF_CALLBACK_REGISTRATION[]
      {
          new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(FETCH_PLACEHOLDERS),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS
                } ,
           new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(CANCEL_FETCH_PLACEHOLDERS),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_PLACEHOLDERS
                } ,
          new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(FETCH_DATA),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA
                } ,
          new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(CANCEL_FETCH_DATA),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA
                } ,
          new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(NOTIFY_FILE_OPEN_COMPLETION),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_FILE_OPEN_COMPLETION
                } ,
          new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(NOTIFY_FILE_CLOSE_COMPLETION),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION
                } ,
           new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(NOTIFY_DELETE),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE
                } ,
           new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(NOTIFY_DELETE_COMPLETION),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE_COMPLETION
                } ,
           new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(NOTIFY_RENAME),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME
                } ,
            new CF_CALLBACK_REGISTRATION {
                    Callback = new CF_CALLBACK(NOTIFY_RENAME_COMPLETION),
                    Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME_COMPLETION
                } ,
           CF_CALLBACK_REGISTRATION.CF_CALLBACK_REGISTRATION_END
      };

        SyncContext.ConnectionKey = default;

        HRESULT ret = CfConnectSyncRoot(SyncContext.LocalRootFolder, _callbackMappings,
            IntPtr.Zero,
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO |
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH,
            out SyncContext.ConnectionKey);

        if (ret.Succeeded)
        {
            _isConnected = true;
            Styletronix.Debug.WriteLine("Connected", System.Diagnostics.TraceLevel.Verbose);
        }
        else
        {
            Styletronix.Debug.WriteLine("Connection failed!", System.Diagnostics.TraceLevel.Error);
        }
        ret.ThrowIfFailed();

        InitWatcher();


        Styletronix.Debug.WriteLine("Connect to Server...", System.Diagnostics.TraceLevel.Info);
        GenericResult connectResult = await SyncContext.ServerProvider.Connect().ConfigureAwait(false);
        Styletronix.Debug.WriteLine("Connect result: " + connectResult.Status.ToString(), System.Diagnostics.TraceLevel.Verbose);

        // FullSync should be initiated by ServerProvider after connection.
        //Styletronix.Debug.WriteLine("Full Sync...", System.Diagnostics.TraceLevel.Info);
        //await SyncDataAsync(SyncMode.Full, GlobalShutDownToken);

        ret = CfUpdateSyncProviderStatus(SyncContext.ConnectionKey, CF_SYNC_PROVIDER_STATUS.CF_PROVIDER_STATUS_IDLE);
        if (ret.Succeeded == false) { Styletronix.Debug.WriteLine("Fehler bei CfUpdateSyncProviderStatus: " + ret.ToString(), System.Diagnostics.TraceLevel.Warning); }

        Styletronix.Debug.WriteLine("Ready", System.Diagnostics.TraceLevel.Verbose);
    }
    public async Task Stop()
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        GlobalShutDownTokenSource.Cancel();
        StopWatcher();
        fileRangeManager.Dispose();

        await syncGate.WaitAsync().ConfigureAwait(false);
        syncGate.Release();
        await retryGate.WaitAsync().ConfigureAwait(false);
        retryGate.Release();

        try
        {
            await Task.WhenAll(FetchDataWorkerThread, DeleteQueue.Completion, RenameQueue.Completion, RemoteChangesQueue.Completion,
                LocalChangedDataQueueTask ?? Task.CompletedTask, RemoteChangedDataQueueTask ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Styletronix.Debug.LogException(ex);
        }

        LocalChangedDataQueue.Dispose();
        RemoteChangedDataQueue.Dispose();

        _ = await SyncContext.ServerProvider.Disconnect().ConfigureAwait(false);
        if (_isConnected)
        {
            CfUpdateSyncProviderStatus(SyncContext.ConnectionKey, CF_SYNC_PROVIDER_STATUS.CF_PROVIDER_STATUS_TERMINATED);
            HRESULT result = CfDisconnectSyncRoot(SyncContext.ConnectionKey);
            result.ThrowIfFailed();
            _isConnected = false;
        }

        pendingLocalDeletes.Clear();
        pendingLocalRenames.Clear();
    }

    public async Task DeleteLocalData()
    {
        await Stop();

        HRESULT ret = CfUnregisterSyncRoot(SyncContext.LocalRootFolder);
        Styletronix.Debug.WriteLine("UnregisterSyncRoot: " + ret.ToString(), System.Diagnostics.TraceLevel.Verbose);

        try
        {
            if (Directory.Exists(SyncContext.LocalRootFolder))
            {
                Directory.Delete(SyncContext.LocalRootFolder, true);
            }
        }
        catch (Exception ex)
        {
            Styletronix.Debug.WriteLine("Delete Root Folder: " + ex.ToString(), System.Diagnostics.TraceLevel.Error);
        }
    }
    //public Task RevertAllPlaceholders()
    //{
    //    //throw new NotImplementedException("This function is currently not working and requires internal modifications!");

    //    return RevertAllPlaceholders(new CancellationToken());
    //}

    private bool MaintenanceInProgress = false;

    //public async Task RevertAllPlaceholders(CancellationToken ctx)
    //{
    //    Styletronix.Debug.WriteLine("RevertAllPlaceholders", System.Diagnostics.TraceLevel.Verbose);
    //    MaintenanceInProgress = true;

    //    Styletronix.Debug.WriteLine("RevertAllPlaceholders: FullSync", System.Diagnostics.TraceLevel.Verbose);

    //    //await SyncDataAsync(SyncMode.Full);

    //    //StopWatcher();

    //    Styletronix.Debug.WriteLine("TODO: RevertAllPlaceholders ASYNC", System.Diagnostics.TraceLevel.Info);

    //    foreach (string item in Directory.EnumerateFileSystemEntries(SyncContext.LocalRootFolder, "*", SearchOption.AllDirectories))
    //    {
    //        using ExtendedPlaceholderState pl = new(item);
    //        if (pl.IsPlaceholder && !pl.IsDirectory)
    //        {
    //            pl.SetPinState(CF_PIN_STATE.CF_PIN_STATE_EXCLUDED);

    //            if (pl.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL))
    //            {
    //                Styletronix.Debug.WriteLine("DELETE ", System.Diagnostics.TraceLevel.Verbose);
    //                File.Delete(item);
    //            }
    //            else
    //            {
    //                pl.RevertPlaceholder(true).ThrowOnFailure();
    //            }
    //        }

    //        await Unregister();

    //        await Task.CompletedTask;
    //    }
    //}


    public readonly ConcurrentDictionary<string, FailedData> FailedDataQueue = new();

    // TODO: Restructure of Queues to have one queue containing path, sync mode and optional remote placeholder supplied from ServerProvider during change notification.
    // TODO: Add abiltity to reduce queue to folder path if many files inside folder changed.
    private MultiQueue<string> LocalChangedDataQueue = new();
    private MultiQueue<string> RemoteChangedDataQueue = new();

    private Task LocalChangedDataQueueTask;
    private Task RemoteChangedDataQueueTask;

    private void InitWatcher()
    {
        Styletronix.Debug.WriteLine("InitWatcher", System.Diagnostics.TraceLevel.Verbose);

        StopWatcher();

        ChangedDataCancellationTokenSource = new CancellationTokenSource();
        ChangedDataCancellationTokenSource.Token.Register(() => LocalChangedDataQueue.Complete());
        ChangedDataCancellationTokenSource.Token.Register(() => RemoteChangedDataQueue.Complete());

        LocalChangedDataQueueTask = CreateLocalChangedDataQueueTask();
        RemoteChangedDataQueueTask = CreateRemoteChangedDataQueueTask();

        watcher = new FileSystemWatcher
        {
            Path = SyncContext.LocalRootFolder,
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.Attributes | NotifyFilters.LastWrite | NotifyFilters.Size,
            Filter = "*"
        };
        watcher.Error += new ErrorEventHandler(FileSystemWatcher_OnError);
        watcher.Changed += new FileSystemEventHandler(FileSystemWatcher_OnChanged);
        watcher.Created += new FileSystemEventHandler(FileSystemWatcher_OnChanged);
        watcher.EnableRaisingEvents = true;
    }
    private void StopWatcher()
    {
        if (ChangedDataCancellationTokenSource != null)
        {
            ChangedDataCancellationTokenSource.Cancel();
        }

        if (watcher != null)
        {
            Styletronix.Debug.WriteLine("StopWatcher", System.Diagnostics.TraceLevel.Verbose);
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
            watcher = null;
        }
    }


    private Task CreateLocalChangedDataQueueTask()
    {
        return Task.Factory.StartNew(async () =>
        {
            while (!LocalChangedDataQueue.CancellationToken.IsCancellationRequested)
            {
                string item = await LocalChangedDataQueue.WaitTakeNextAsync().ConfigureAwait(false);

                if (LocalChangedDataQueue.CancellationToken.IsCancellationRequested) { break; }

                if (item != null)
                {
                    DisposableObject<string> itemLock = LocalChangedDataQueue.LockItemDisposable(item);
                    try
                    {
                        await ProcessFileChanged(item, SyncMode.Local);
                    }
                    catch (Exception ex)
                    {
                        Styletronix.Debug.LogException(ex);
                    }
                    finally
                    {
                        // Delay before releasing itemLock
                        _ = Task.Delay(20).ContinueWith(_ => itemLock.Dispose());
                    }
                }
            }
        }, LocalChangedDataQueue.CancellationToken, TaskCreationOptions.LongRunning |
        TaskCreationOptions.RunContinuationsAsynchronously, TaskScheduler.Default).Unwrap();
    }
    private Task CreateRemoteChangedDataQueueTask()
    {
        return Task.Factory.StartNew(async () =>
        {
            while (!RemoteChangedDataQueue.CancellationToken.IsCancellationRequested)
            {
                string item = await RemoteChangedDataQueue.WaitTakeNextAsync().ConfigureAwait(false);

                if (RemoteChangedDataQueue.CancellationToken.IsCancellationRequested) { break; }

                if (item != null)
                {
                    DisposableObject<string> itemLock = RemoteChangedDataQueue.LockItemDisposable(item);
                    try
                    {
                        await ProcessFileChanged(item, SyncMode.Full);
                    }
                    catch (Exception ex)
                    {
                        Styletronix.Debug.LogException(ex);
                    }
                    finally
                    {
                        // Delay before releasing itemLock
                        _ = Task.Delay(20).ContinueWith(_ => itemLock.Dispose());
                    }
                }
            }
        }, RemoteChangedDataQueue.CancellationToken, TaskCreationOptions.LongRunning |
        TaskCreationOptions.RunContinuationsAsynchronously, TaskScheduler.Default).Unwrap();
    }

    private async Task<bool> ProcessFileChanged(string path, SyncMode syncMode)
    {
        CancellationToken token = ChangedDataCancellationTokenSource.Token;
        try
        {
            QueuedItemsCountChanged?.Invoke(this, LocalChangedDataQueue.Count() + RemoteChangedDataQueue.Count());

            await ProcessChangedDataAsync(path, syncMode, token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            RecordFailedSync(path, syncMode, ex);
            return false;
        }
    }

    private void RecordFailedSync(string path, SyncMode syncMode, Exception exception)
    {
        Styletronix.Debug.LogException(exception);
        DateTime now = DateTime.Now;
        FailedDataQueue.AddOrUpdate(path,
            new FailedData
            {
                LastException = exception,
                LastTry = now,
                NextTry = now.AddSeconds(20),
                SyncMode = syncMode
            },
            (_, current) => new FailedData
            {
                LastException = exception,
                LastTry = now,
                NextTry = now.AddSeconds(20),
                RetryCount = current.RetryCount + 1,
                SyncMode = current.SyncMode > syncMode ? current.SyncMode : syncMode
            });
        FailedDataQueueChanged?.Invoke(this, FailedDataQueue.Count());
    }

    private async Task TryProcessScannedEntryAsync(string path, ExtendedPlaceholderState localPlaceholder,
        DynamicServerPlaceholder remotePlaceholder, SyncMode syncMode, CancellationToken token)
    {
        try
        {
            await ProcessChangedDataAsync(path, localPlaceholder, remotePlaceholder, syncMode, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && token.IsCancellationRequested))
        {
            RecordFailedSync(path, syncMode, exception);
        }
    }

    private async Task ProcessChangedDataAsync(string fullPath, SyncMode syncMode, CancellationToken ctx)
    {
        ctx.ThrowIfCancellationRequested();
        if (IsRenamePendingFor(GetRelativePath(fullPath)))
            throw new IOException("A server rename is still pending: " + fullPath);

        try
        {
            File.GetAttributes(fullPath);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        using ExtendedPlaceholderState localPlaceHolder = new(fullPath);
        await ProcessChangedDataAsync(fullPath, localPlaceHolder, syncMode, ctx).ConfigureAwait(false);
    }
    private async Task ProcessChangedDataAsync(string fullPath, ExtendedPlaceholderState localPlaceHolder, SyncMode syncMode, CancellationToken ctx)
    {
        await ProcessChangedDataAsync(fullPath, localPlaceHolder, new DynamicServerPlaceholder(GetRelativePath(fullPath), localPlaceHolder.IsDirectory, this.SyncContext), syncMode, ctx);
    }


    public class ProcessChangedDataArgs
    {
        public string FullPath;
        public ExtendedPlaceholderState LocalPlaceHolder;
        public DynamicServerPlaceholder RemotePlaceholder;
        public SyncMode SyncMode;
    }

    private async Task ProcessChangedDataAsync(string fullPath, ExtendedPlaceholderState localPlaceHolder, DynamicServerPlaceholder remotePlaceholder, SyncMode syncMode, CancellationToken ctx)
    {
        ctx.ThrowIfCancellationRequested();
        string relativePath = GetRelativePath(fullPath);
        Styletronix.Debug.WriteLine("ProcessFileChanged: " + relativePath, System.Diagnostics.TraceLevel.Verbose);

        // Convert to placeholder if required
        if (!localPlaceHolder.ConvertToPlaceholder(false))
            throw new Exception("Convert to Placeholder failed");


        // Ignore special files.
        if (IsExcludedFile(fullPath, localPlaceHolder.Attributes))
        {
            Styletronix.Debug.WriteLine("File excluded: " + fullPath, System.Diagnostics.TraceLevel.Verbose);
            localPlaceHolder.SetPinState(CF_PIN_STATE.CF_PIN_STATE_EXCLUDED);
            localPlaceHolder.SetInSyncState(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC);
        }
        else if (localPlaceHolder.PlaceholderInfoStandard.PinState == CF_PIN_STATE.CF_PIN_STATE_EXCLUDED)
        {
            localPlaceHolder.SetPinState(CF_PIN_STATE.CF_PIN_STATE_INHERIT);
        }


        if (localPlaceHolder.PlaceholderInfoStandard.PinState == CF_PIN_STATE.CF_PIN_STATE_EXCLUDED)
        {
            Styletronix.Debug.WriteLine("Skip File excluded: " + fullPath, System.Diagnostics.TraceLevel.Verbose);
            return;
        }

        if (localPlaceHolder.IsDirectory)
        {
            //if (syncMode == SyncMode.Full)
            //{
                if ((await remotePlaceholder.GetPlaceholder()) == null)
                {
                    // Directory does not exist on Server
                    if (localPlaceHolder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC))
                    {
                        // Directory remotely deleted if it was in sync.
                        Styletronix.Debug.WriteLine("TODO: Remove local Directory if empty...", System.Diagnostics.TraceLevel.Warning);
                        // TODO: Check if local files require sync
                        // If upload is required, ignore delete request.
                        // if all files in sync, delete Directory recursive.
                        Directory.Delete(localPlaceHolder.FullPath, false);
                        return;
                    }
                    else
                    {
                        // File locally created or modified while deleted on Server
                        Styletronix.Debug.WriteLine("Create Directory on Server: " + relativePath, System.Diagnostics.TraceLevel.Info);

                        CreateFileResult creatResult = await SyncContext.ServerProvider.CreateFileAsync(relativePath, true);
                        creatResult.ThrowOnFailure();

                        localPlaceHolder.UpdatePlaceholder(creatResult.Placeholder,
                               CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC).ThrowOnFailure();

                        return;
                    }
                }
            //}
        }
        else
        {
            if (localPlaceHolder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL) && localPlaceHolder.PlaceholderInfoStandard.ModifiedDataSize > 0)
                throw new IOException("Cannot replace a partially hydrated file with local changes: " + fullPath);

            // Compare with remote file if Full Sync
            if (syncMode == SyncMode.Full)
            {
                if ((await remotePlaceholder.GetPlaceholder()) == null)
                // New local file or remote deleted File
                {
                    // File does not exist on Server
                    if (localPlaceHolder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC))
                    {
                        // File remotely deleted if it was in sync.
                        MoveToRecycleBin(localPlaceHolder);
                        return;
                    }
                    else
                    {
                        // File locally created or modified while deleted on Server
                        WriteFileCloseResult uploadFileToServerResult = await UploadFileToServer(fullPath, ctx);
                        uploadFileToServerResult.ThrowOnFailure();
                        return;
                    }
                }

                // Validate ETag
                ValidateETag(localPlaceHolder, (await remotePlaceholder.GetPlaceholder()));
            }


            // local file full populated and out of sync
            if (localPlaceHolder.PlaceholderInfoStandard.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_NOT_IN_SYNC &&
                !localPlaceHolder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL))
            {
                // Local File changed: Upload to Server
                if (await remotePlaceholder.GetPlaceholder() == null || (localPlaceHolder.LastWriteTime > (await remotePlaceholder.GetPlaceholder()).LastWriteTime))
                {
                    await UploadFileToServer(fullPath, ctx);
                    localPlaceHolder.Reload();
                }
                else
                {
                    Placeholder serverVersion = await remotePlaceholder.GetPlaceholder();
                    await CreatePreviousVersion(fullPath, ctx);
                    ctx.ThrowIfCancellationRequested();
                    if (localPlaceHolder.PlaceholderInfoStandard.PinState == CF_PIN_STATE.CF_PIN_STATE_PINNED)
                    {
                        HydratePlaceholder(localPlaceHolder, serverVersion);
                    }
                    else
                    {
                        localPlaceHolder.UpdatePlaceholder(serverVersion,
                            CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE).ThrowOnFailure();
                    }

                    return;
                }
            }

            // Dehydration requested
            if (localPlaceHolder.PlaceholderInfoStandard.PinState == CF_PIN_STATE.CF_PIN_STATE_UNPINNED)
            {
                await DehydratePlaceholder(localPlaceHolder, await remotePlaceholder.GetPlaceholder(), ctx);
                return;
            }

            // Hydration requested
            if (localPlaceHolder.PlaceholderInfoStandard.PinState == CF_PIN_STATE.CF_PIN_STATE_PINNED && localPlaceHolder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL))
            {
                HydratePlaceholder(localPlaceHolder, await remotePlaceholder.GetPlaceholder());
                return;
            }

            // local file not fully populated and out of sync -> Update and Dehydrate
            if (localPlaceHolder.PlaceholderInfoStandard.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_NOT_IN_SYNC &&
                localPlaceHolder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL))
            {
                Placeholder serverVersion = await remotePlaceholder.GetPlaceholder()
                    ?? throw new FileNotFoundException("The server file is missing.", fullPath);
                localPlaceHolder.UpdatePlaceholder(serverVersion,
                    CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC).ThrowOnFailure();

                return;
            }

            // Info if placeholder is still not in sync
            // TODO: Retry at a later time.
            if (localPlaceHolder.PlaceholderInfoStandard.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_NOT_IN_SYNC)
            {
                Styletronix.Debug.WriteLine("Not in Sync after processing: " + fullPath, System.Diagnostics.TraceLevel.Warning);

                unchecked
                {
                    throw new System.ComponentModel.Win32Exception((int)NtStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC, "Not in Sync after processing: " + fullPath);
                }
            }
        }
    }

    private static void ValidateETag(ExtendedPlaceholderState localPlaceHolder, Placeholder remotePlaceholder)
    {
        if (localPlaceHolder?.ETag != remotePlaceholder?.ETag || localPlaceHolder?.PlaceholderInfoStandard.ModifiedDataSize > 0)
        {
            localPlaceHolder?.SetInSyncState(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_NOT_IN_SYNC).ThrowOnFailure();
        }
        else
        {
            if (localPlaceHolder?.PlaceholderInfoStandard.ModifiedDataSize == 0)
            {
                localPlaceHolder?.SetInSyncState(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC).ThrowOnFailure();
            }
        }
    }

    private async Task HydratePlaceholderAsync(ExtendedPlaceholderState localPlaceHolder, Placeholder remotePlaceholder)
    {
        if (localPlaceHolder.PlaceholderInfoStandard.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC)
        {
            // Local File in Sync: Hydrate....
            (await localPlaceHolder.HydratePlaceholderAsync()).ThrowOnFailure();
        }
        else
        {
            bool pinned = (localPlaceHolder.PlaceholderInfoStandard.PinState == CF_PIN_STATE.CF_PIN_STATE_PINNED);
            if (pinned)
            {
                localPlaceHolder.SetPinState(CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED);
            }

            // Local File not in Sync: Update placeholder, dehydrate, hydrate....
            GenericResult updateResult = localPlaceHolder.UpdatePlaceholder(remotePlaceholder, CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE);

            if (pinned)
            {
                localPlaceHolder.SetPinState(CF_PIN_STATE.CF_PIN_STATE_PINNED);
            }

            updateResult.ThrowOnFailure();

            (await localPlaceHolder.HydratePlaceholderAsync()).ThrowOnFailure();
        }
    }
    private void HydratePlaceholder(ExtendedPlaceholderState localPlaceHolder, Placeholder remotePlaceholder)
    {
        if (localPlaceHolder.PlaceholderInfoStandard.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC)
        {
            // Local File in Sync: Hydrate....
            localPlaceHolder.HydratePlaceholder().ThrowOnFailure();
        }
        else
        {
            if (remotePlaceholder == null)
                throw new FileNotFoundException("The server file is missing.", localPlaceHolder.FullPath);

            bool pinned = (localPlaceHolder.PlaceholderInfoStandard.PinState == CF_PIN_STATE.CF_PIN_STATE_PINNED);
            if (pinned)
            {
                localPlaceHolder.SetPinState(CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED);
            }

            // Local File not in Sync: Update placeholder, dehydrate, hydrate....
            GenericResult updateResult = localPlaceHolder.UpdatePlaceholder(remotePlaceholder, CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE);

            if (pinned)
            {
                localPlaceHolder.SetPinState(CF_PIN_STATE.CF_PIN_STATE_PINNED);
            }

            updateResult.ThrowOnFailure();

            localPlaceHolder.HydratePlaceholder().ThrowOnFailure();
        }
    }

    private async Task DehydratePlaceholder(ExtendedPlaceholderState localPlaceHolder, Placeholder remotePlaceholder, CancellationToken ctx)
    {
        if (localPlaceHolder.PlaceholderInfoStandard.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC)
        {
            // Local file in Sync: Dehydrate
            localPlaceHolder.DehydratePlaceholder(false).ThrowOnFailure();
        }
        else
        {
            if (remotePlaceholder == null)
                throw new FileNotFoundException("The server file is missing.", localPlaceHolder.FullPath);

            if (localPlaceHolder.LastWriteTime <= remotePlaceholder.LastWriteTime)
            {
                // Preserve locally available content before replacing it with the server version.
                if (!localPlaceHolder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL))
                    await CreatePreviousVersion(localPlaceHolder.FullPath, ctx);

                localPlaceHolder.UpdatePlaceholder(remotePlaceholder,
                    CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE |
                    CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC).ThrowOnFailure();
            }
            else
            {
                // Local file newer than Server: Upload, dehydrate, update MetaData
                if (!localPlaceHolder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL))
                {
                    // Upload if local file is fully available
                    await UploadFileToServer(localPlaceHolder.FullPath, ctx);
                    localPlaceHolder.Reload();
                }

                localPlaceHolder.UpdatePlaceholder(remotePlaceholder,
                     CF_UPDATE_FLAGS.CF_UPDATE_FLAG_VERIFY_IN_SYNC |
                    CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE |
                    CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC).ThrowOnFailure();
            }
        }

        localPlaceHolder.SetPinState(CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED);
        return;
    }

    public async Task CreatePreviousVersion(string fullPath, CancellationToken ctx)
    {
        ctx.ThrowIfCancellationRequested();
        string relativePath = GetRelativePath(fullPath);
        using var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        string backupPath = SyncProviderUtils.CreateVersionedBackupPath(SyncContext.LocalRootFolder, relativePath);
        string stagingPath = Path.Combine(Path.GetDirectoryName(backupPath), Guid.NewGuid().ToString("N"));

        try
        {
            using (var backup = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await source.CopyToAsync(backup, 81920, ctx).ConfigureAwait(false);
                await backup.FlushAsync(ctx).ConfigureAwait(false);
            }

            File.SetLastWriteTimeUtc(stagingPath, File.GetLastWriteTimeUtc(fullPath));
            ctx.ThrowIfCancellationRequested();
            File.Move(stagingPath, backupPath);
        }
        finally
        {
            File.Delete(stagingPath);
        }
    }

    public bool IsExcludedFile(string relativeOrFullPath)
    {
        foreach (string match in fileExclusions)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(relativeOrFullPath, match, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return true;
        }

        return false;
    }
    public bool IsExcludedFile(string relativeOrFullPath, FileAttributes attributes)
    {
        if (attributes.HasFlag(FileAttributes.System) || attributes.HasFlag(FileAttributes.Temporary))
            return true;

        return IsExcludedFile(relativeOrFullPath);
    }


    private void MoveToRecycleBin(ExtendedPlaceholderState localPlaceHolder)
    {
        if (localPlaceHolder.IsPlaceholder)
        {
            localPlaceHolder.SetPinState(CF_PIN_STATE.CF_PIN_STATE_EXCLUDED);
            localPlaceHolder.SetInSyncState(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC);

            if (localPlaceHolder.IsDirectory)
            {
                // TODO: Delete Directory....
            }
            else
            {
                if (localPlaceHolder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL))
                {
                    //localPlaceHolder.RevertPlaceholder(true);
                    File.Delete(localPlaceHolder.FullPath);
                }
                else
                {
                    string recyclePath = SyncProviderUtils.CreateVersionedBackupPath(
                        SyncContext.LocalRootFolder, GetRelativePath(localPlaceHolder.FullPath));
                    localPlaceHolder.RevertPlaceholder(false).ThrowOnFailure();
                    File.Move(localPlaceHolder.FullPath, recyclePath);
                }
            }
        }
    }
    private async Task<WriteFileCloseResult> UploadFileToServer(string fullPath, CancellationToken ctx)
    {
        Styletronix.Debug.WriteLine("Upload File: " + fullPath, System.Diagnostics.TraceLevel.Info);

        string relativePath = GetRelativePath(fullPath);
        int currentChunkSize = GetChunkSize();

        IWriteFileAsync writeFileAsync = SyncContext.ServerProvider.GetNewWriteFile();
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable ignored1 = writeFileAsync.ConfigureAwait(false);

        using var sourceHandle = Windows.Win32.PInvoke.CreateFileW(
            fullPath,
            (uint)(Kernel32.FileAccess.FILE_GENERIC_READ | Kernel32.FileAccess.FILE_WRITE_ATTRIBUTES),
            Windows.Win32.Storage.FileSystem.FILE_SHARE_MODE.FILE_SHARE_READ,
            null,
            Windows.Win32.Storage.FileSystem.FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            Windows.Win32.Storage.FileSystem.FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OVERLAPPED,
            null);
        if (sourceHandle.IsInvalid)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

        using FileStream fStream = new(sourceHandle, FileAccess.Read, currentChunkSize, isAsync: true);

        // Set to "NOT IN SYNC" to retry uploads if failed
        SetInSyncState(fStream.SafeFileHandle, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_NOT_IN_SYNC);

        Placeholder localPlaceHolder = new(fullPath);

        long currentOffset = 0;
        byte[] buffer = new byte[currentChunkSize];

        using SafeTransferKey TransferKey = new(fStream.SafeFileHandle);

        WriteFileOpenResult openResult = await writeFileAsync.OpenAsync(new OpenAsyncParams()
        {
            RelativeFileName = relativePath,
            FileInfo = localPlaceHolder,
            CancellationToken = ctx,
            mode = UploadMode.FullFile,
            ETag = localPlaceHolder.ETag
        });
        openResult.ThrowOnFailure();

        int readBytes = await fStream.ReadAsync(buffer, 0, currentChunkSize, ctx);
        while (readBytes > 0)
        {
            ctx.ThrowIfCancellationRequested();

            ReportProviderProgress(TransferKey, localPlaceHolder.FileSize, currentOffset + readBytes, relativePath);

            WriteFileWriteResult writeResult = await writeFileAsync.WriteAsync(buffer, 0, currentOffset, readBytes);
            writeResult.ThrowOnFailure();

            currentOffset += readBytes;
            readBytes = await fStream.ReadAsync(buffer, 0, currentChunkSize, ctx);
        };

        if (currentOffset != localPlaceHolder.FileSize)
            throw new IOException("The local file size changed during upload: " + fullPath);

        WriteFileCloseResult closeResult = await writeFileAsync.CloseAsync(ctx.IsCancellationRequested == false);
        closeResult.ThrowOnFailure();

        ctx.ThrowIfCancellationRequested();

        // Update local LastWriteTime. Use Server Time to ensure consistent change time.
        if (closeResult.Placeholder != null)
        {
            if (localPlaceHolder.LastWriteTime != closeResult.Placeholder.LastWriteTime)
            {
                if (!Windows.Win32.PInvoke.SetFileTime(sourceHandle, null, null, closeResult.Placeholder.LastWriteTime.ToFileTimeStruct()))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        CfSetInSyncState(fStream.SafeFileHandle, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC,
            CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE).ThrowIfFailed();
        fStream.Close();

        Styletronix.Debug.WriteLine("Upload File Completed: " + fullPath, System.Diagnostics.TraceLevel.Verbose);

        return closeResult;
    }


    //private async Task FindLocalChangedDataRecursive(string folder, CancellationToken ctx, SyncMode syncMode)
    //{
    //    bool fileFound;

    //    if (folder.IndexOf(@"$Recycle.bin" ,StringComparison.CurrentCultureIgnoreCase )>=0)
    //        return;

    //    Styletronix.Debug.WriteLine("FindLocalChangedData: " + folder, System.Diagnostics.TraceLevel.Verbose);

    //    if (syncMode != SyncMode.Local)
    //    {
    //        using ExtendedPlaceholderState pl = new(folder);
    //        pl.EnableOnDemandPopulation();
    //    }

    //    using Kernel32.SafeSearchHandle findHandle = Kernel32.FindFirstFile(@"\\?\" + folder + @"\*", out WIN32_FIND_DATA findData);
    //    fileFound = (findHandle.IsInvalid == false);

    //    while (fileFound)
    //    {
    //        if (findData.cFileName != "." && findData.cFileName != ".." && findData.cFileName != @"$Recycle.bin")
    //        {
    //            using ExtendedPlaceholderState localPlaceholder = new(findData, folder);

    //            if (localPlaceholder.IsDirectory)
    //            {
    //                if (localPlaceholder.IsPlaceholder)
    //                {
    //                    if (!localPlaceholder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PARTIAL) ||
    //                        !localPlaceholder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC))
    //                    {
    //                        await FindLocalChangedDataRecursive(folder + "\\" + findData.cFileName, ctx, syncMode);
    //                    }
    //                    else
    //                    {

    //                    }
    //                }
    //                else
    //                {
    //                    AddFileToChangeQueue(folder + "\\" + findData.cFileName);
    //                    await FindLocalChangedDataRecursive(folder + "\\" + findData.cFileName, ctx, syncMode);
    //                }
    //            }
    //            else
    //            {
    //                if (syncMode.HasFlag(SyncMode.Local))
    //                {
    //                    if (!localPlaceholder.PlaceholderState.HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC))
    //                    {
    //                        AddFileToChangeQueue(folder + "\\" + findData.cFileName);
    //                    }
    //                }
    //                else
    //                {
    //                    AddFileToChangeQueue(folder + "\\" + findData.cFileName);
    //                }
    //            }
    //        }

    //        if (ctx.IsCancellationRequested) { return; }
    //        fileFound = Kernel32.FindNextFile(findHandle, out findData);
    //    }
    //}



    internal string GetRelativePath(string fullPath)
    {
        return SyncProviderUtils.GetRelativePathWithinRoot(
            Path.GetFullPath(SyncContext.LocalRootFolder), Path.GetFullPath(fullPath));
    }

    private string GetCallbackRelativePath(string normalizedPath)
    {
        return SyncProviderUtils.GetRelativePathWithinRoot(SyncContext.LocalRootFolderNormalized, normalizedPath);
    }

    internal string GetRelativePath(in CF_CALLBACK_INFO callbackInfo) =>
        GetCallbackRelativePath(callbackInfo.NormalizedPath);

    internal string GetRelativePath(in CF_CALLBACK_PARAMETERS.RENAME callbackInfo) =>
        GetCallbackRelativePath(callbackInfo.TargetPath);

    internal string GetLocalFullPath(in CF_CALLBACK_INFO callbackInfo) =>
        GetLocalFullPath(GetRelativePath(callbackInfo));

    internal string GetLocalFullPath(string relativePath) =>
        SyncProviderUtils.ResolveSyncPath(SyncContext.LocalRootFolder, relativePath, allowRoot: true);

    internal int GetChunkSize()
    {
        int currentChunkSize = Math.Min(chunkSize, SyncContext.ServerProvider.PreferredServerProviderSettings.MaxChunkSize);
        currentChunkSize = Math.Max(currentChunkSize, SyncContext.ServerProvider.PreferredServerProviderSettings.MinChunkSize);
        return currentChunkSize;
    }


    public void ReportProviderProgress(CF_TRANSFER_KEY transferKey, long total, long completed, string relativePath)
    {
        // Report progress to System
        HRESULT ret = CfReportProviderProgress(SyncContext.ConnectionKey, transferKey, total, completed);
        Styletronix.Debug.LogResponse(ret);


        // Report progress to components
        try
        {
            FileProgressEvent?.Invoke(this, new FileProgressEventArgs(relativePath, completed, total));
        }
        catch (Exception ex)
        {
            Styletronix.Debug.LogException(ex);
        }
    }

    private CF_OPERATION_INFO CreateOPERATION_INFO(in CF_CALLBACK_INFO CallbackInfo, CF_OPERATION_TYPE OperationType)
    {
        CF_OPERATION_INFO opInfo = new()
        {
            Type = OperationType,
            ConnectionKey = CallbackInfo.ConnectionKey,
            TransferKey = CallbackInfo.TransferKey,
            CorrelationVector = CallbackInfo.CorrelationVector,
            RequestKey = CallbackInfo.RequestKey
        };

        opInfo.StructSize = (uint)Marshal.SizeOf(opInfo);
        return opInfo;
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposedValue)
        {
            if (disposing)
            {
                fileRangeManager?.Dispose();
                LocalChangedDataQueue?.Dispose();
            }

            disposedValue = true;
        }
    }
    public void Dispose()
    {
        // Ändern Sie diesen Code nicht. Fügen Sie Bereinigungscode in der Methode "Dispose(bool disposing)" ein.
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
