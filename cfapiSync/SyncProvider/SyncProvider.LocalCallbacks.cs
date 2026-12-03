using Styletronix.CloudSyncProvider;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using Vanara.PInvoke;
using static Styletronix.CloudFilterApi;
using static Styletronix.CloudFilterApi.SafeHandlers;
using static Vanara.PInvoke.CldApi;

public partial class SyncProvider
{
    private CF_CALLBACK_REGISTRATION[] _callbackMappings;
    private FileSystemWatcher watcher;
    private Task FetchDataWorkerThread;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> FetchPlaceholdersCancellationTokens = new();
    private ActionBlock<DeleteAction> DeleteQueue;
    private ActionBlock<bool> RenameQueue;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingRename> pendingLocalRenames =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentQueue<PendingRename> confirmedLocalRenames = new();

    private sealed class PendingRename
    {
        public string Source;
        public string Destination;
        public bool IsDirectory;
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, DeleteAction> pendingLocalDeletes = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeleteAction> confirmedLocalDeletes =
        new(StringComparer.OrdinalIgnoreCase);
    private FileRangeManager fileRangeManager;
    public event EventHandler<FileProgressEventArgs> FileProgressEvent;

    private readonly string[] ExcludedProcessesForFetchPlaceholders = new string[] {
        @".*\\SearchProtocolHost\.exe.*", // This process tries to index folders which are just a few seconds before marked as "ENABLE_ON_DEMAND_POPULATION" which results in unwanted repopulation.
        @".*\\svchost\.exe.*StorSvc" // This process cleans old data. Fetching of placeholders is not required for this process
    };

    public void FETCH_PLACEHOLDERS(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        var opInfo = CreateOPERATION_INFO(CallbackInfo, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS);

        bool cancelFetch = SyncContext.ServerProvider.Status != ServerProviderStatus.Connected;

        if (!cancelFetch && !CallbackInfo.ProcessInfo.IsNull)
        {
            string commandLine = CallbackInfo.ProcessInfo.Value?.CommandLine;
            foreach (string process in ExcludedProcessesForFetchPlaceholders)
            {
                if (!string.IsNullOrEmpty(commandLine) &&
                    System.Text.RegularExpressions.Regex.IsMatch(commandLine, process))
                {
                    cancelFetch = true;
                    break;
                }
            }
        }

        if (cancelFetch)
        {
            CF_OPERATION_PARAMETERS.TRANSFERPLACEHOLDERS TpParam = new()
            {
                PlaceholderArray = IntPtr.Zero,
                Flags = CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_NONE,
                PlaceholderCount = 0,
                PlaceholderTotalCount = 0,
                CompletionStatus = new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE)
            };
            CF_OPERATION_PARAMETERS opParams = CF_OPERATION_PARAMETERS.Create(TpParam);
            HRESULT executeResult = CfExecute(opInfo, ref opParams);

            Styletronix.Debug.LogResponse(executeResult);
            return;
        }


        string relativePath = GetRelativePath(CallbackInfo);
        string fullPath = GetLocalFullPath(CallbackInfo);

        CancellationTokenSource ctx = new();

        FetchPlaceholdersCancellationTokens.AddOrUpdate(relativePath, ctx, (k, v) =>
        {
            v?.Cancel();
            return ctx;
        });

        FETCH_PLACEHOLDERS_Internal(relativePath, opInfo, CallbackParameters.FetchPlaceholders.Pattern, ctx.Token);
    }
    public void CANCEL_FETCH_PLACEHOLDERS(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        Styletronix.Debug.WriteLine("Cancel Fetch Placeholders " + CallbackInfo.NormalizedPath, System.Diagnostics.TraceLevel.Info);

        if (FetchPlaceholdersCancellationTokens.TryRemove(GetRelativePath(CallbackInfo), out CancellationTokenSource ctx))
        {
            ctx.Cancel();
            Styletronix.Debug.WriteLine("Fetch Placeholder Cancelled" + CallbackInfo.NormalizedPath, System.Diagnostics.TraceLevel.Verbose);
        }
    }
    public void FETCH_DATA(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        bool stopping = GlobalShutDownToken.IsCancellationRequested;
        bool cancelFetch = stopping || SyncContext.ServerProvider.Status != ServerProviderStatus.Connected;

        if (cancelFetch)
        {
            NtStatus status = stopping
                ? NtStatus.STATUS_CLOUD_FILE_REQUEST_ABORTED
                : NtStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE;
            Styletronix.Debug.WriteLine($"FETCH_DATA refused: {status}", System.Diagnostics.TraceLevel.Info);

            var opInfo = CreateOPERATION_INFO(CallbackInfo, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA);
            CF_OPERATION_PARAMETERS.TRANSFERDATA TpParam = new()
            {
                Length = CallbackParameters.FetchData.RequiredLength,
                Offset = CallbackParameters.FetchData.RequiredFileOffset,
                Buffer = IntPtr.Zero,
                Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
                CompletionStatus = new NTStatus((uint)status)
            };
            CF_OPERATION_PARAMETERS opParams = CF_OPERATION_PARAMETERS.Create(TpParam);
            Styletronix.Debug.LogResponse(CfExecute(opInfo, ref opParams));
            return;
        }


        Styletronix.Debug.WriteLine(@"FETCH_DATA: Priority " + CallbackInfo.PriorityHint +
            @" / R " + CallbackParameters.FetchData.RequiredFileOffset + @" - " + CallbackParameters.FetchData.RequiredLength +
            @" / O " + CallbackParameters.FetchData.OptionalFileOffset + @" - " + CallbackParameters.FetchData.OptionalLength +
            @" / " + CallbackInfo.NormalizedPath, System.Diagnostics.TraceLevel.Info);


        long length = CallbackParameters.FetchData.RequiredLength;
        long offset = CallbackParameters.FetchData.RequiredFileOffset;
        int currentChunkSize = GetChunkSize();

        if ((offset + length) == CallbackParameters.FetchData.OptionalFileOffset)
        {
            if (length < currentChunkSize)
            {
                length = Math.Min(currentChunkSize, CallbackParameters.FetchData.OptionalLength + length);
            }
        }

        DataActions data = new()
        {
            FileOffset = offset,
            Length = length,
            NormalizedPath = CallbackInfo.NormalizedPath,
            PriorityHint = CallbackInfo.PriorityHint,
            TransferKey = CallbackInfo.TransferKey,
            RequestKey = CallbackInfo.RequestKey,
            Id = CallbackInfo.NormalizedPath + "!" + CallbackParameters.FetchData.RequiredFileOffset + "!" + CallbackParameters.FetchData.RequiredLength
        };

        fileRangeManager.Add(data);
    }
    public void CANCEL_FETCH_DATA(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        Styletronix.Debug.WriteLine(@"CANCEL_FETCH_DATA: " +
            @" / " + CallbackParameters.Cancel.FetchData.FileOffset + @" - " + CallbackParameters.Cancel.FetchData.Length +
            @" / " + CallbackInfo.NormalizedPath, System.Diagnostics.TraceLevel.Verbose);

        fileRangeManager.CancelFetch(new DataActions
        {
            FileOffset = CallbackParameters.Cancel.FetchData.FileOffset,
            Length = CallbackParameters.Cancel.FetchData.Length,
            NormalizedPath = CallbackInfo.NormalizedPath,
            TransferKey = CallbackInfo.TransferKey,
            RequestKey = CallbackInfo.RequestKey,
            Id = CallbackInfo.NormalizedPath + "!" + CallbackParameters.Cancel.FetchData.FileOffset + "!" + CallbackParameters.Cancel.FetchData.Length
        });
    }
    public void NOTIFY_FILE_OPEN_COMPLETION(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        Styletronix.Debug.WriteLine("NOTIFY_FILE_OPEN_COMPLETION: " + CallbackInfo.NormalizedPath);
        LocalChangedDataQueue.LockItem(GetLocalFullPath(CallbackInfo));
    }
    public void NOTIFY_FILE_CLOSE_COMPLETION(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        Styletronix.Debug.WriteLine("NOTIFY_FILE_CLOSE_COMPLETION: " + CallbackInfo.NormalizedPath);
        // on file close seems to be redundant with FileSystemWatcher, but due to internal locks and filtering, it does not affect performance.
        // Maybe filesystemwatcher is not required ??
        // What happens if the file is a streamed movie file?? Does it permanently get triggered while playback??
        LocalChangedDataQueue.UnlockItem(GetLocalFullPath(CallbackInfo));

        AddFileToLocalChangeQueue(GetLocalFullPath(CallbackInfo), false);
    }
    public void NOTIFY_DELETE(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        Styletronix.Debug.WriteLine("Delete requested: " + CallbackInfo.NormalizedPath);
        CF_OPERATION_INFO operation = CreateOPERATION_INFO(CallbackInfo, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DELETE);
        NTStatus status = NTStatus.STATUS_SUCCESS;
        DeleteAction delete = null;
        long fileId = unchecked((long)CallbackInfo.FileId);
        try
        {
            if (MaintenanceInProgress || GlobalShutDownToken.IsCancellationRequested)
            {
                status = new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL);
            }
            else
            {
                string relativePath = GetRelativePath(CallbackInfo);
                if (!IsExcludedFile(relativePath))
                {
                    using var placeholder = new ExtendedPlaceholderState(GetLocalFullPath(relativePath));
                    if (placeholder.PlaceholderInfoStandard.PinState != CF_PIN_STATE.CF_PIN_STATE_EXCLUDED)
                    {
                        if (SyncContext.ServerProvider.Status != ServerProviderStatus.Connected)
                        {
                            status = new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE);
                        }
                        else
                        {
                            delete = new DeleteAction
                            {
                                RelativePath = relativePath,
                                IsDirectory = CallbackParameters.Delete.Flags.HasFlag(CF_CALLBACK_DELETE_FLAGS.CF_CALLBACK_DELETE_FLAG_IS_DIRECTORY)
                            };
                            pendingLocalDeletes[fileId] = delete;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Styletronix.Debug.LogException(ex);
            status = new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL);
        }

        CF_OPERATION_PARAMETERS parameters = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.ACKDELETE
        {
            Flags = CF_OPERATION_ACK_DELETE_FLAGS.CF_OPERATION_ACK_DELETE_FLAG_NONE,
            CompletionStatus = status
        });
        HRESULT result = CfExecute(operation, ref parameters);
        if (!result.Succeeded && delete != null)
            ((ICollection<KeyValuePair<long, DeleteAction>>)pendingLocalDeletes).Remove(new(fileId, delete));

        Styletronix.Debug.LogResponse(result);
    }

    public void NOTIFY_DELETE_COMPLETION(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        Styletronix.Debug.WriteLine("Delete completed: " + CallbackInfo.NormalizedPath);
        if (!pendingLocalDeletes.TryRemove(unchecked((long)CallbackInfo.FileId), out DeleteAction delete))
            return;

        confirmedLocalDeletes[delete.RelativePath] = delete;
        DeleteQueue.Post(delete);
    }

    public void NOTIFY_RENAME(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        Styletronix.Debug.WriteLine("Rename requested: " + CallbackInfo.NormalizedPath + " -> " + CallbackParameters.Rename.TargetPath);
        CF_OPERATION_INFO operation = CreateOPERATION_INFO(CallbackInfo, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_RENAME);
        try
        {
            NOTIFY_RENAME_Internal(GetRelativePath(CallbackInfo), GetRelativePath(CallbackParameters.Rename),
                CallbackParameters.Rename.Flags.HasFlag(CF_CALLBACK_RENAME_FLAGS.CF_CALLBACK_RENAME_FLAG_IS_DIRECTORY),
                operation);
        }
        catch (Exception ex)
        {
            Styletronix.Debug.LogException(ex);
            AcknowledgeRename(operation, NTStatus.STATUS_ACCESS_DENIED);
        }
    }

    public void NOTIFY_RENAME_COMPLETION(in CF_CALLBACK_INFO CallbackInfo, in CF_CALLBACK_PARAMETERS CallbackParameters)
    {
        Styletronix.Debug.WriteLine("Rename completed: " + CallbackParameters.RenameCompletion.SourcePath + " -> " + CallbackInfo.NormalizedPath);
        try
        {
            ConfirmRename(GetCallbackRelativePath(CallbackParameters.RenameCompletion.SourcePath),
                GetRelativePath(CallbackInfo));
        }
        catch (Exception ex)
        {
            Styletronix.Debug.LogException(ex);
        }
    }

    private void ConfirmRename(string source, string destination)
    {
        if (pendingLocalRenames.TryRemove(GetRenameKey(source, destination), out PendingRename rename))
        {
            confirmedLocalRenames.Enqueue(rename);
            RenameQueue.Post(true);
        }
    }

    private async void FileSystemWatcher_OnError(object sender, ErrorEventArgs e)
    {
        Styletronix.Debug.WriteLine("FileSystemWatcher Error: " + e.GetException().Message, System.Diagnostics.TraceLevel.Warning);

        CancellationToken token = GlobalShutDownToken;
        try
        {
            await Task.Delay(2000, token).ConfigureAwait(false);
            await SyncDataAsync(SyncMode.Local, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }
    private void FileSystemWatcher_OnChanged(object sender, FileSystemEventArgs e)
    {
        //if (SyncContext.ServerProvider.PreferredServerProviderSettings.PreferFullDirSync)
        //{
        //    if(SyncContext.ServerProvider.Status == ServerProviderStatus.Connected)
        //        LocalSyncTimer.Change(TimeSpan.FromSeconds(5), LocalSyncTimerInterval);
        //}
        //else
        //{
        AddFileToLocalChangeQueue(e.FullPath, false);
        //}
    }


    private void AddFileToLocalChangeQueue(string fullPath, bool ignoreLock)
    {
        if (MaintenanceInProgress)
            return;

        if (IsExcludedFile(fullPath))
            return;

        LocalChangedDataQueue.TryAdd(fullPath, ignoreLock);
    }



    public async void FETCH_PLACEHOLDERS_Internal(string relativePath, CF_OPERATION_INFO opInfo, string pattern, CancellationToken cancellationToken)
    {
        Styletronix.Debug.WriteLine("Fetch Placeholder: " + relativePath, System.Diagnostics.TraceLevel.Info);

        string fullPath = GetLocalFullPath(relativePath);

        //TODO: Transfer Placeholders in Chunks for large directories.
        //Question: What is considere a large directory? > 1000 entries? Let ServerProvider decide
        // - Get partial file list of large Directory.
        // - Add to partial and full list.
        // - Send partial list to  CfExecute.
        // - Clear partial list.
        // - Get next partial file list
        // - Repeat until completed.
        // - Compare full list after last CFExecute.
        // - Use pattern


        using SafePlaceHolderList infos = new();
        NtStatus completionStatus = NtStatus.STATUS_SUCCESS;

        // Get Filelist from Server
        GenericResult<List<Placeholder>> getServerFileListResult = await GetServerFileListAsync(relativePath, cancellationToken);
        if (!getServerFileListResult.Succeeded)
        {
            completionStatus = getServerFileListResult.Status;
        }
        else
        {
            // Create CreatePlaceholderInfo for each Cloud File
            foreach (Placeholder placeholder in getServerFileListResult.Data)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                if (!confirmedLocalDeletes.ContainsKey(Path.Combine(relativePath, placeholder.RelativeFileName)))
                    infos.Add(Styletronix.CloudFilterApi.CreatePlaceholderInfo(placeholder, Guid.NewGuid().ToString()));
            };
        }


        // Directorys which do not exist on Server should not throw any exception.
        if (completionStatus == NtStatus.STATUS_NOT_A_CLOUD_FILE)
        {

            completionStatus = NtStatus.STATUS_SUCCESS;
        }


        using DisposableObject<string> lockItem = LocalChangedDataQueue.LockItemDisposable(fullPath);



        uint total = (uint)infos.Count;
        CF_OPERATION_PARAMETERS.TRANSFERPLACEHOLDERS TpParam = new()
        {
            PlaceholderArray = infos,
            Flags = CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION,
            PlaceholderCount = total,
            PlaceholderTotalCount = total,
            CompletionStatus = new NTStatus((uint)completionStatus)
        };
        CF_OPERATION_PARAMETERS opParams = CF_OPERATION_PARAMETERS.Create(TpParam);
        HRESULT executeResult = CfExecute(opInfo, ref opParams);
        Styletronix.Debug.LogResponse(executeResult);

        FetchPlaceholdersCancellationTokens.TryRemove(relativePath, out CancellationTokenSource _);

        if (completionStatus != NtStatus.STATUS_SUCCESS || !executeResult.Succeeded)
            return;

        // Validate local Placeholders. CfExecute only adds missing entries, but does not check existing data.

        // Get Local FileList
        List<Placeholder> localPlaceholders = GetLocalFileList(fullPath, cancellationToken);

        foreach (Placeholder remotePlaceholder in getServerFileListResult.Data)
        {
            Placeholder localPlaceholder = (from a in localPlaceholders where string.Equals(a.RelativeFileName, remotePlaceholder.RelativeFileName, StringComparison.CurrentCultureIgnoreCase) select a).FirstOrDefault();

            if (remotePlaceholder.FileAttributes.HasFlag(FileAttributes.Directory) == false && remotePlaceholder.ETag != localPlaceholder?.ETag)
            {
                AddFileToLocalChangeQueue(GetLocalFullPath(Path.Combine(relativePath, remotePlaceholder.RelativeFileName)), true);
            }
        }

        foreach (Placeholder item in localPlaceholders)
        {
            if (!(from a in getServerFileListResult.Data where string.Equals(a.RelativeFileName, item.RelativeFileName, StringComparison.CurrentCultureIgnoreCase) select a).Any())
            {
                AddFileToLocalChangeQueue(GetLocalFullPath(Path.Combine(relativePath, item.RelativeFileName)), true);
            }
        }
    }
    public void NOTIFY_RENAME_Internal(string RelativeFileName, string RelativeFileNameDestination, bool isDirectory, CF_OPERATION_INFO opInfo)
    {
        NTStatus status = PrepareRename(RelativeFileName, RelativeFileNameDestination, isDirectory, out PendingRename rename);
        string key = GetRenameKey(RelativeFileName, RelativeFileNameDestination);
        if (rename != null)
            pendingLocalRenames[key] = rename;

        if (!AcknowledgeRename(opInfo, status) && rename != null)
            ((ICollection<KeyValuePair<string, PendingRename>>)pendingLocalRenames).Remove(new(key, rename));
    }

    private static string GetRenameKey(string source, string destination) => source + '\0' + destination;

    private NTStatus PrepareRename(string source, string destination, bool isDirectory, out PendingRename rename)
    {
        rename = null;
        if (MaintenanceInProgress || GlobalShutDownToken.IsCancellationRequested)
            return new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_REQUEST_ABORTED);

        if (source.Length == 0 || destination.Length == 0)
            return NTStatus.STATUS_ACCESS_DENIED;

        GetLocalFullPath(source);
        GetLocalFullPath(destination);
        bool excludedSource = IsExcludedFile(source);
        bool excludedDestination = IsExcludedFile(destination);
        if (!excludedSource && !excludedDestination && SyncContext.ServerProvider.Status != ServerProviderStatus.Connected)
            return new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE);

        if (!excludedDestination)
            rename = new PendingRename { Source = source, Destination = destination, IsDirectory = isDirectory };

        return NTStatus.STATUS_SUCCESS;
    }

    private static bool AcknowledgeRename(CF_OPERATION_INFO operation, NTStatus status)
    {
        CF_OPERATION_PARAMETERS parameters = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.ACKRENAME
        {
            Flags = CF_OPERATION_ACK_RENAME_FLAGS.CF_OPERATION_ACK_RENAME_FLAG_NONE,
            CompletionStatus = status
        });
        HRESULT result = CfExecute(operation, ref parameters);
        Styletronix.Debug.LogResponse(result);
        return result.Succeeded;
    }

    private bool IsRenamePendingFor(string path)
    {
        return confirmedLocalRenames.Any(rename =>
            IsAtOrBelowPath(path, rename.Source) || IsAtOrBelowPath(path, rename.Destination));
    }

    private static bool IsAtOrBelowPath(string path, string root)
    {
        return path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private async Task ApplyConfirmedRenamesAsync()
    {
        while (!GlobalShutDownToken.IsCancellationRequested &&
            SyncContext.ServerProvider.Status == ServerProviderStatus.Connected &&
            confirmedLocalRenames.TryPeek(out PendingRename rename))
        {
            bool needsUpload = IsExcludedFile(rename.Source);
            try
            {
                if (!needsUpload)
                {
                    MoveFileResult result = await SyncContext.ServerProvider.MoveFileAsync(rename.Source, rename.Destination,
                        rename.IsDirectory).ConfigureAwait(false);
                    if (result.Status == NtStatus.STATUS_NOT_A_CLOUD_FILE)
                    {
                        GetFileInfoResult destination = await SyncContext.ServerProvider.GetFileInfo(rename.Destination,
                            rename.IsDirectory).ConfigureAwait(false);
                        needsUpload = destination.Status == NtStatus.STATUS_NOT_A_CLOUD_FILE;
                        if (!needsUpload)
                            destination.ThrowOnFailure();
                    }
                    else
                    {
                        result.ThrowOnFailure();
                    }
                }
            }
            catch (Exception ex)
            {
                Styletronix.Debug.LogException(ex);
                return;
            }

            confirmedLocalRenames.TryDequeue(out _);
            if (needsUpload)
                AddFileToLocalChangeQueue(GetLocalFullPath(rename.Destination), true);
        }
    }

    private async Task DeleteConfirmedFileAsync(DeleteAction delete)
    {
        string relativePath = delete.RelativePath;
        if (GlobalShutDownToken.IsCancellationRequested || IsRenamePendingFor(relativePath) ||
            SyncContext.ServerProvider.Status != ServerProviderStatus.Connected ||
            !confirmedLocalDeletes.TryGetValue(relativePath, out DeleteAction current) || current != delete)
            return;

        try
        {
            string fullPath = GetLocalFullPath(relativePath);
            using var lockFile = LocalChangedDataQueue.LockItemDisposable(fullPath);
            bool existsLocally;
            try
            {
                File.GetAttributes(fullPath);
                existsLocally = true;
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                existsLocally = false;
            }

            // A new local entry at the same path supersedes the earlier deletion.
            if (!existsLocally)
            {
                DeleteFileResult result = await SyncContext.ServerProvider.DeleteFileAsync(relativePath, delete.IsDirectory)
                    .ConfigureAwait(false);
                result.ThrowOnFailure();
            }

            ((ICollection<KeyValuePair<string, DeleteAction>>)confirmedLocalDeletes).Remove(new(relativePath, delete));
        }
        catch (Exception ex)
        {
            Styletronix.Debug.LogException(ex);
        }
    }

    private Task FetchDataWorker()
    {
        return Task.Factory.StartNew(async () =>
        {
            while (!fileRangeManager.CancellationToken.IsCancellationRequested && !GlobalShutDownToken.IsCancellationRequested)
            {
                FetchRange item = await fileRangeManager.WaitTakeNextAsync().ConfigureAwait(false);
                if (fileRangeManager.CancellationToken.IsCancellationRequested || GlobalShutDownToken.IsCancellationRequested) { break; }
                if (item != null)
                {
                    try
                    {
                        await FetchDataAsync(item).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Styletronix.Debug.WriteLine(ex.ToString(), System.Diagnostics.TraceLevel.Error);
                    }
                }
            }
        }, fileRangeManager.CancellationToken, TaskCreationOptions.LongRunning |
        TaskCreationOptions.RunContinuationsAsynchronously, TaskScheduler.Default).Unwrap();
    }

    private void FailDownloadRange(CF_OPERATION_INFO operation, FetchRange request, long offset, long end, NTStatus status)
    {
        CF_OPERATION_PARAMETERS parameters = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERDATA
        {
            Offset = offset,
            Length = end - offset,
            Buffer = IntPtr.Zero,
            Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
            CompletionStatus = status
        });
        Styletronix.Debug.LogResponse(CfExecute(operation, ref parameters));
        fileRangeManager.RemoveRange(request, offset, end);
    }

    private async Task FetchDataAsync(FetchRange data)
    {
        FetchRange request = data;
        CF_OPERATION_INFO opInfo = new()
        {
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = SyncContext.ConnectionKey,
            TransferKey = request.TransferKey,
            RequestKey = request.RequestKey
        };
        opInfo.StructSize = (uint)Marshal.SizeOf(opInfo);

        try
        {
            string relativePath = GetCallbackRelativePath(data.NormalizedPath);
            string targetFullPath = GetLocalFullPath(relativePath);
            int currentChunkSize = GetChunkSize();
            NTStatus CompletionStatus = NTStatus.STATUS_SUCCESS;

            Styletronix.Debug.WriteLine("Fetch DataRange " + data.RangeStart + " - " + data.RangeEnd + " / " + relativePath, System.Diagnostics.TraceLevel.Info);
            using var download = CancellationTokenSource.CreateLinkedTokenSource(GlobalShutDownToken);
            CancellationToken ctx = download.Token;
            ctx.ThrowIfCancellationRequested();

            if (IsRenamePendingFor(relativePath))
            {
                FailDownloadRange(opInfo, request, data.RangeStart, data.RangeEnd,
                    new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_IN_USE));
                return;
            }

            if (IsExcludedFile(targetFullPath))
            {
                FailDownloadRange(opInfo, request, data.RangeStart, data.RangeEnd,
                    new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL));
                return;
            }

            ExtendedPlaceholderState localPlaceholder = null;
            try
            {
                localPlaceholder = new(targetFullPath);

                using IReadFileAsync fetchFile = SyncContext.ServerProvider.GetNewReadFile();
                ReadFileOpenResult openAsyncResult = await fetchFile.OpenAsync(new OpenAsyncParams()
                {
                    RelativeFileName = relativePath,
                    CancellationToken = ctx,
                    ETag = localPlaceholder?.ETag
                });

                ctx.ThrowIfCancellationRequested();
                CompletionStatus = new NTStatus((uint)openAsyncResult.Status);
                //using ExtendedPlaceholderState localPlaceholder = new(targetFullPath);

                // Compare ETag to verify Sync of cloud and local file
                if (CompletionStatus == NTStatus.STATUS_SUCCESS)
                {
                    if (openAsyncResult.Placeholder?.ETag != localPlaceholder.ETag)
                    {
                        Styletronix.Debug.WriteLine("ETag Validation FAILED: " + relativePath, System.Diagnostics.TraceLevel.Info);
                        CompletionStatus = new NTStatus((uint)Styletronix.CloudFilterApi.NtStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC);
                        openAsyncResult.Message = Styletronix.CloudFilterApi.NtStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC.ToString();
                    }
                }

                if (CompletionStatus != NTStatus.STATUS_SUCCESS)
                {
                    Styletronix.Debug.WriteLine($"Open failed ({openAsyncResult.Status}): {relativePath}", System.Diagnostics.TraceLevel.Info);

                    FailDownloadRange(opInfo, request, data.RangeStart, data.RangeEnd, CompletionStatus);

                    if (openAsyncResult.Status != NtStatus.STATUS_NOT_A_CLOUD_FILE)
                        localPlaceholder.SetInSyncState(CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_NOT_IN_SYNC);
                    return;
                }

                byte[] stackBuffer = new byte[stackSize];
                byte[] buffer = new byte[currentChunkSize];

                long minRangeStart = long.MaxValue;
                long totalRead = 0;

                while (data != null && !ctx.IsCancellationRequested)
                {
                    minRangeStart = Math.Min(minRangeStart, data.RangeStart);
                    long currentRangeStart = data.RangeStart;
                    long currentRangeEnd = data.RangeEnd;

                    long currentOffset = currentRangeStart;

                    int readLength = (int)Math.Min(currentRangeEnd - currentOffset, currentChunkSize);

                    if (readLength > 0 && ctx.IsCancellationRequested == false)
                    {
                        ReadFileReadResult readResult = await fileRangeManager.ReadAsync(
                            fetchFile, buffer, request, currentOffset, readLength, download).ConfigureAwait(false);
                        if (readResult == null)
                        {
                            if (ctx.IsCancellationRequested)
                                return;
                            data = fileRangeManager.TakeNext(request);
                            continue;
                        }
                        if (data.RangeEnd <= currentOffset || data.RangeStart > currentOffset)
                        {
                            data = fileRangeManager.TakeNext(request);
                            continue;
                        }

                        if (!readResult.Succeeded || readResult.BytesRead == 0)
                        {
                            NTStatus status = readResult.Succeeded
                                ? new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_NOT_IN_SYNC)
                                : new NTStatus((uint)readResult.Status);
                            FailDownloadRange(opInfo, request, currentOffset, currentRangeEnd, status);
                            data = fileRangeManager.TakeNext(request);
                            continue;
                        }

                        int dataRead = readResult.BytesRead;

                        unsafe
                        {
                            fixed (byte* StackBuffer = stackBuffer)
                            {
                                int stackTransfered = 0;
                                while (stackTransfered < dataRead)
                                {
                                    if (ctx.IsCancellationRequested) { return; }

                                    int realStackSize = Math.Min(stackSize, dataRead - stackTransfered);
                                    long transferOffset = currentOffset + stackTransfered;
                                    if (!fileRangeManager.ContainsRange(request, transferOffset, transferOffset + realStackSize))
                                        break;

                                    Marshal.Copy(buffer, stackTransfered, (IntPtr)StackBuffer, realStackSize);

                                    CF_OPERATION_PARAMETERS.TRANSFERDATA TpParam = new()
                                    {
                                        Length = realStackSize,
                                        Offset = currentOffset + stackTransfered,
                                        Buffer = (IntPtr)StackBuffer,
                                        Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
                                        CompletionStatus = CompletionStatus
                                    };
                                    CF_OPERATION_PARAMETERS opParams = CF_OPERATION_PARAMETERS.Create(TpParam);

                                    HRESULT ret = CfExecute(opInfo, ref opParams);
                                    if (!ret.Succeeded)
                                    {
                                        Styletronix.Debug.LogResponse(ret);
                                        FailDownloadRange(opInfo, request, transferOffset, currentRangeEnd,
                                            new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL));
                                        break;
                                    }

                                    fileRangeManager.RemoveRange(request, transferOffset, transferOffset + realStackSize);
                                    stackTransfered += realStackSize;
                                    totalRead += realStackSize;
                                }
                            }
                        }

                        ReportProviderProgress(data.TransferKey, currentRangeEnd - minRangeStart, totalRead, relativePath);
                    }

                    data = fileRangeManager.TakeNext(request);
                }

                await fetchFile.CloseAsync();
            }
            finally
            {
                localPlaceholder?.Dispose();
            }


            if (ctx.IsCancellationRequested)
            {
                Styletronix.Debug.WriteLine("FETCH_DATA CANCELED", System.Diagnostics.TraceLevel.Info);
            }
            else
            {
                Styletronix.Debug.WriteLine("FETCH_DATA Completed", System.Diagnostics.TraceLevel.Verbose);
            }
        }
        catch (OperationCanceledException) when (GlobalShutDownToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Styletronix.Debug.WriteLine("FETCH_DATA FAILED " + ex.ToString(), System.Diagnostics.TraceLevel.Error);
            FetchRange remaining = fileRangeManager.TakeNext(request);
            while (remaining != null)
            {
                FailDownloadRange(opInfo, request, remaining.RangeStart, remaining.RangeEnd,
                    new NTStatus((uint)NtStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL));
                remaining = fileRangeManager.TakeNext(request);
            }
        }
    }



    private class FileRangeManager : IDisposable
    {
        private readonly object lockObject = new();
        private readonly List<FetchRange> filesToProcess = new();
        private readonly AutoResetEventAsync autoResetEventAsync = new();
        private readonly CancellationTokenSource cancellationToken = new();

        private CancellationTokenSource activeRead;
        private FetchRange activeRequest;
        private long activeStart;
        private long activeEnd;

        public CancellationToken CancellationToken => cancellationToken.Token;

        private static bool SameRequest(FetchRange left, FetchRange right) =>
            left.NormalizedPath == right.NormalizedPath && left.TransferKey.Equals(right.TransferKey) &&
            left.RequestKey.Equals(right.RequestKey);

        public bool ContainsRange(FetchRange request, long start, long end)
        {
            lock (lockObject)
                return filesToProcess.Any(range => SameRequest(range, request) &&
                    range.RangeStart <= start && range.RangeEnd >= end);
        }

        public async Task<ReadFileReadResult> ReadAsync(IReadFileAsync file, byte[] buffer,
            FetchRange request, long offset, int count, CancellationTokenSource read)
        {
            lock (lockObject)
            {
                if (!ContainsRange(request, offset, offset + count))
                    return null;

                activeRead = read;
                activeRequest = request;
                activeStart = offset;
                activeEnd = offset + count;
            }

            try
            {
                var result = await file.ReadAsync(buffer, 0, offset, count).ConfigureAwait(false);
                return read.IsCancellationRequested ? null : result;
            }
            catch (OperationCanceledException) when (read.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                lock (lockObject)
                    activeRead = null;
            }
        }

        public void CancelFetch(DataActions data)
        {
            lock (lockObject)
            {
                var request = new FetchRange(data);
                Cancel(request);
                if (activeRead != null && SameRequest(activeRequest, request) &&
                    activeStart < data.FileOffset + data.Length && activeEnd > data.FileOffset)
                    activeRead.Cancel();
            }
        }
        public async Task<FetchRange> WaitTakeNextAsync()
        {
            FetchRange x = TakeNext();

            if (x == null)
            {
                await autoResetEventAsync.WaitAsync(CancellationToken).ConfigureAwait(false);
                lock (lockObject)
                {
                    FetchRange t = TakeNext();
                    return t;
                }
            }
            else
            {
                return x;
            }
        }
        public FetchRange TakeNext()
        {
            FetchRange ret = null;

            lock (lockObject)
            {
                ret = filesToProcess.OrderByDescending(a => a.PriorityHint)
                    .OrderBy(a => a.RangeStart).FirstOrDefault();

            }

            return ret;
        }
        public FetchRange TakeNext(FetchRange request)
        {
            FetchRange ret = null;

            lock (lockObject)
            {
                ret = filesToProcess.Where(a => SameRequest(a, request))
                    .OrderBy(a => a.RangeStart).FirstOrDefault();
            }

            return ret;
        }

        public void Add(DataActions data)
        {
            lock (lockObject)
            {
                var request = new FetchRange(data);
                if (request.RangeEnd <= request.RangeStart)
                    return;
                filesToProcess.Add(request);
                Combine(request);
            }

            autoResetEventAsync.Set();
        }
        private void Combine(FetchRange request)
        {
            bool exitLoop = false;
            while (!exitLoop)
            {
                exitLoop = true;

                foreach (FetchRange item2 in filesToProcess.Where(a => SameRequest(a, request)).OrderBy(a => a.RangeStart))
                {
                    FetchRange item3 = filesToProcess.Where(a => SameRequest(a, request) && a.RangeStart <= item2.RangeEnd && a.RangeEnd >= item2.RangeStart && a != item2).OrderBy(a => a.RangeStart).FirstOrDefault();
                    if (item3 != null)
                    {
                        item2.RangeStart = Math.Min(item2.RangeStart, item3.RangeStart);
                        item2.RangeEnd = Math.Max(item2.RangeEnd, item3.RangeEnd);
                        filesToProcess.Remove(item3);

                        exitLoop = false;
                        break;
                    }
                }
            }
        }
        private void Cancel(FetchRange request)
        {
            List<FetchRange> removeItems = new();
            List<FetchRange> addItems = new();

            lock (lockObject)
            {
                long rangeStart = request.RangeStart;
                long rangeEnd = request.RangeEnd;

                if (rangeEnd <= rangeStart)
                    return;

                foreach (FetchRange item in filesToProcess.Where(a => SameRequest(a, request) && a.RangeStart < rangeEnd && a.RangeEnd > rangeStart).OrderBy(a => a.RangeStart))
                {
                    if (item.RangeStart >= rangeStart && item.RangeEnd <= rangeEnd)
                    {
                        item.RangeStart = 0;
                        item.RangeEnd = 0;
                        removeItems.Add(item);
                        continue;
                    }

                    if (item.RangeStart >= rangeStart && item.RangeStart < rangeEnd)
                    {
                        item.RangeStart = rangeEnd;
                    }

                    if (item.RangeEnd <= rangeEnd && item.RangeEnd > rangeStart)
                    {
                        item.RangeEnd = rangeStart;
                    }

                    if (item.RangeStart < rangeStart && item.RangeEnd > rangeEnd)
                    {
                        FetchRange newItem = new()
                        {
                            NormalizedPath = item.NormalizedPath,
                            PriorityHint = item.PriorityHint,
                            TransferKey = item.TransferKey,
                            RequestKey = item.RequestKey,
                            RangeStart = rangeEnd,
                            RangeEnd = item.RangeEnd
                        };

                        item.RangeEnd = rangeStart;

                        addItems.Add(newItem);
                    }

                    if (item.RangeEnd <= item.RangeStart)
                    {
                        removeItems.Add(item);
                    }
                    if (item.RangeStart < 0)
                    {
                        throw new ArgumentOutOfRangeException("RangeStart < 0");
                    }
                }

                foreach (FetchRange item in removeItems)
                {
                    filesToProcess.Remove(item);
                }
                foreach (FetchRange item in addItems)
                {
                    filesToProcess.Add(item);
                }

                Combine(request);
            }
        }
        public void RemoveRange(FetchRange request, long rangeStart, long rangeEnd)
        {
            Cancel(new FetchRange
            {
                NormalizedPath = request.NormalizedPath,
                TransferKey = request.TransferKey,
                RequestKey = request.RequestKey,
                RangeStart = rangeStart,
                RangeEnd = rangeEnd
            });
        }

        private bool disposedValue;
        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    cancellationToken.Cancel();
                }

                disposedValue = true;
            }
        }
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }

    /// <summary>
    /// Used to Queue local file changes and delay processing start.
    /// </summary>
    /// <typeparam name="t"></typeparam>
    private class MultiQueue<t> : IDisposable
    {
        private readonly object lockObject = new();
        private readonly List<t> itemsToProcess = new();
        private readonly AutoResetEventAsync autoResetEventAsync = new();
        private readonly CancellationTokenSource CancellationTokenSource = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<t, int> LockTable = new();
        private readonly Timer AddTimer;

        public CancellationToken CancellationToken => CancellationTokenSource.Token;
        public int RestartDelay = 1000;
        public int WaitForAddingCompleted = 4000;

        public MultiQueue()
        {
            AddTimer = new(AddTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
        }

        public Task<t> WaitTakeNextAsync()
        {
            lock (lockObject)
            {
                if (TryTakeNext(out t data))
                {
                    return Task.FromResult(data);
                }
                else
                {
                    return Task.Run(async () =>
                   {
                       await autoResetEventAsync.WaitAsync(CancellationToken).ConfigureAwait(false);
                       if (RestartDelay > 0)
                           await Task.Delay(RestartDelay, CancellationToken);

                       return await WaitTakeNextAsync();
                   }, CancellationToken);
                }
            }
        }
        internal bool TryTakeNext(out t data)
        {
            if (itemsToProcess.Any())
            {
                foreach (var item in itemsToProcess)
                {
                    if (!IsItemLocked(item))
                    {
                        data = item;
                        itemsToProcess.Remove(item);
                        return true;
                    }
                }

                data = default;
                return false;
            }
            else
            {
                data = default;
                return false;
            }
        }
        /// <summary>
        /// Locks item for subsequent adds... While the LockItem is not Disposed, the list does not add the item to list if it is requested by Add or TryAdd
        /// </summary>
        /// <param name="item"></param>
        /// <returns>IDisposable Item which holds the Lock for the item and releases the lock after disposable</returns>
        public DisposableObject<t> LockItemDisposable(t item)
        {
            LockTable.AddOrUpdate(item, 1, (k, v) => v + 1);

            return new DisposableObject<t>(UnlockItem, item);
        }
        public void LockItem(t item)
        {
            LockTable.AddOrUpdate(item, 1, (k, v) => v + 1);
        }
        public void UnlockItem(t item)
        {
            lock (lockObject)
            {
                if (LockTable.AddOrUpdate(item, 0, (k, v) => v - 1) <= 0 &&
                    !CancellationToken.IsCancellationRequested)
                    AddTimer.Change(WaitForAddingCompleted, Timeout.Infinite);
            }
        }
        public bool IsItemLocked(t item)
        {
            LockTable.TryGetValue(item, out int value);

            return value != 0;
        }
        public void Reset()
        {
            lock (lockObject)
                itemsToProcess.Clear();
        }
        public void Add(t data, bool ignoreLock)
        {
            TryAdd(data, ignoreLock);
        }
        public bool TryAdd(t data, bool ignoreLock)
        {
            lock (lockObject)
            {
                if (!CancellationToken.IsCancellationRequested && !itemsToProcess.Contains(data))
                {
                    if (!ignoreLock && IsItemLocked(data))
                        return false;

                    itemsToProcess.Add(data);

                    AddTimer.Change(WaitForAddingCompleted, Timeout.Infinite);

                    return true;
                }
            }

            return false;
        }
        public void Cancel(t data)
        {
            lock (lockObject)
            {
                itemsToProcess.Remove(data);
            }
        }
        public void Complete()
        {
            CancellationTokenSource.Cancel();
        }
        public int Count()
        {
            lock (lockObject)
            {
                return itemsToProcess.Count;
            }
        }

        private void AddTimerCallback(object stateInfo)
        {
            autoResetEventAsync.Set();
        }

        private bool disposedValue;
        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    lock (lockObject)
                    {
                        CancellationTokenSource.Cancel();
                        AddTimer.Dispose();
                    }
                }

                disposedValue = true;
            }
        }
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }

    public class DisposableObject<T> : IDisposable
    {
        private bool disposedValue;
        private readonly Action<T> disposeAction;
        private readonly T value;

        public DisposableObject(Action<T> disposeAction, T value)
        {
            this.value = value;
            this.disposeAction = disposeAction;
        }
        public T Value => value;

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    disposeAction?.Invoke(value);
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
}
