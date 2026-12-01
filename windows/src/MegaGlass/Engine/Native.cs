// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;

namespace MegaGlass.Engine;

// The C interface of native/include/megaglass.h. Callbacks are passed as `nint` function
// pointers to [UnmanagedCallersOnly] methods; the contexts are GCHandles.

[StructLayout(LayoutKind.Sequential)]
internal struct MgTransferInfo
{
    public int Tag;
    public int Type;
    public int State;
    public int Stage;
    public int FolderTransferTag;
    public int Flags;
    public ulong NodeHandle;
    public ulong ParentHandle;
    public long TotalBytes;
    public long TransferredBytes;
    public long Speed;
    public int ErrorCode;
    public int Reserved;
    public nint Path;
    public nint ParentPath;
    public nint FileName;
    public nint AppData;
    public nint ErrorText;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgSyncStats
{
    public ulong BackupId;
    public int Scanning;
    public int Syncing;
    public int FolderCount;
    public int FileCount;
    public int UploadCount;
    public int DownloadCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgEvent
{
    public int Kind;
    public int Code;
    public long Number;
    public int Error;
    public int Count;
    public nint Text;
    public nint Handles;
    public nint Transfer;
    public nint SyncStats;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgFolderInfo
{
    public long CurrentSize;
    public long VersionsSize;
    public int Files;
    public int Folders;
    public int Versions;
    public int Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgAccountDetails
{
    public int ProLevel;
    public int Reserved;
    public long StorageUsed;
    public long StorageMax;
    public long TransferUsed;
    public long TransferMax;
    public long VersionsUsed;
    public long ProExpiration;
    public long CloudUsed;
    public long RubbishUsed;
    public long BackupsUsed;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgNodeInfo
{
    public ulong Handle;
    public ulong ParentHandle;
    public ulong RestoreHandle;
    public long Size;
    public long Created;
    public long Modified;
    public ulong Fingerprint;
    public int Type;
    public int Flags;
    public int Label;
    public int Duration;
    public int Width;
    public int Height;
    public nint Name;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgShareInfo
{
    public nint Email;
    public int Access;
    public int Pending;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgContactInfo
{
    public ulong Handle;
    public nint Email;
    public int Visibility;
    public int Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgContactRequestInfo
{
    public ulong Handle;
    public nint SourceEmail;
    public nint TargetEmail;
    public nint Message;
    public long Created;
    public int Outgoing;
    public int Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgSyncInfo
{
    public ulong BackupId;
    public ulong RemoteHandle;
    public nint Name;
    public nint LocalPath;
    public nint RemotePath;
    public int Type;
    public int RunState;
    public int Error;
    public int Warning;
    public nint ErrorText;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MgStallInfo
{
    public int Reason;
    public int DetectedCloudSide;
    public int ProblemCount;
    public int LocalCount;
    public int CloudCount;
    public int Reserved;
    public nint Problems;
    public nint LocalPaths;
    public nint CloudPaths;
}

internal static unsafe partial class Native
{
    private const string Lib = "MegaGlass.Native";

    public const ulong InvalidHandle = ulong.MaxValue;

    // Event kinds (mg_event_kind).
    public const int EventNodes = 1, EventUsers = 2, EventContactRequests = 3, EventAccount = 4,
        EventSdk = 6, EventRequestFinish = 7, EventTransferStart = 8, EventTransferUpdate = 9, EventTransferError = 10,
        EventTransferFinish = 11, EventSyncsChanged = 12, EventSyncStats = 13, EventSyncGlobal = 14;

    // MegaEvent types.
    public const int SdkEventAccountBlocked = 4, SdkEventFatalError = 17;
    // MegaRequest::TYPE_LOGOUT.
    public const int RequestTypeLogout = 13;

    // Node flags (MG_NODE_*).
    public const int NodeFile = 1 << 0, NodeFolder = 1 << 1, NodeHasThumbnail = 1 << 2, NodeHasPreview = 1 << 3,
        NodeFavourite = 1 << 4, NodeExported = 1 << 5, NodeOutShare = 1 << 6, NodeInShare = 1 << 7, NodeTakenDown = 1 << 8;

    // Node types.
    public const int TypeFile = 0, TypeFolder = 1, TypeRoot = 2, TypeVault = 3, TypeRubbish = 4;

    // Transfer flags (MG_TRANSFER_*).
    public const int TransferFolder = 1 << 0, TransferStreaming = 1 << 1, TransferSync = 1 << 2, TransferFinished = 1 << 3;

    public static string? Utf8(nint value) => value == 0 ? null : Marshal.PtrToStringUTF8(value);

    /// Takes a string that the native library allocated and frees it.
    public static string? Owned(nint value)
    {
        if (value == 0) return null;
        try { return Marshal.PtrToStringUTF8(value); }
        finally { mg_free(value); }
    }

    [LibraryImport(Lib)] public static partial void mg_free(nint pointer);
    [LibraryImport(Lib)] public static partial nint mg_version();
    [LibraryImport(Lib)] public static partial nint mg_alloc_string(nint utf8);
    [LibraryImport(Lib)] public static partial void mg_set_folder_download_name_filter(nint filter);
    [LibraryImport(Lib)] public static partial nint mg_thumbnail_extensions();

    // Engine
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint mg_engine_create(string userAgent, string basePath, int workerThreads, int makeThumbnails,
                                                nint callback, nint context);
    [LibraryImport(Lib)] public static partial void mg_engine_detach(nint engine);
    [LibraryImport(Lib)] public static partial void mg_engine_destroy(nint engine);

    // Requests
    [LibraryImport(Lib)] public static partial int mg_request_type(nint request);
    [LibraryImport(Lib)] public static partial nint mg_request_link(nint request);
    [LibraryImport(Lib)] public static partial nint mg_request_text(nint request);
    [LibraryImport(Lib)] public static partial nint mg_request_name(nint request);
    [LibraryImport(Lib)] public static partial nint mg_request_email(nint request);
    [LibraryImport(Lib)] public static partial nint mg_request_session_key(nint request);
    [LibraryImport(Lib)] public static partial long mg_request_number(nint request);
    [LibraryImport(Lib)] public static partial int mg_request_flag(nint request);
    [LibraryImport(Lib)] public static partial int mg_request_param_type(nint request);
    [LibraryImport(Lib)] public static partial ulong mg_request_node_handle(nint request);
    [LibraryImport(Lib)] public static partial ulong mg_request_parent_handle(nint request);
    [LibraryImport(Lib)] public static partial long mg_request_total_bytes(nint request);
    [LibraryImport(Lib)] public static partial long mg_request_transferred_bytes(nint request);
    [LibraryImport(Lib)] public static partial nint mg_request_public_node(nint request);
    [LibraryImport(Lib)] public static partial int mg_request_handles(nint request, ulong* handles, int capacity);
    [LibraryImport(Lib)] public static partial int mg_request_folder_info(nint request, MgFolderInfo* info);
    [LibraryImport(Lib)] public static partial int mg_request_account_details(nint request, nint engine, MgAccountDetails* details);
    [LibraryImport(Lib)] public static partial nint mg_request_recent_nodes(nint request);

    // Nodes
    [LibraryImport(Lib)] public static partial nint mg_node_get(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial nint mg_node_authorize(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial void mg_node_free(nint node);
    [LibraryImport(Lib)] public static partial void mg_node_snapshot(nint node, MgNodeInfo* info);
    [LibraryImport(Lib)] public static partial ulong mg_root_handle(nint engine, int type);
    [LibraryImport(Lib)] public static partial int mg_is_in_rubbish(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial long mg_link_expiry(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial int mg_access_level(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial long mg_tree_size(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial int mg_version_count(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial nint mg_node_path(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial nint mg_children(nint engine, ulong parent, int order, int folderSizes);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint mg_search(nint engine, string term, ulong parent, int order, nint token, int folderSizes);
    [LibraryImport(Lib)] public static partial nint mg_in_shares(nint engine, int folderSizes);
    [LibraryImport(Lib)] public static partial nint mg_out_shares(nint engine, int order, int folderSizes);
    [LibraryImport(Lib)] public static partial nint mg_public_links(nint engine, int order, int folderSizes);
    [LibraryImport(Lib)] public static partial nint mg_versions(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial nint mg_nodes_for_handles(nint engine, ulong* handles, int count, int folderSizes);
    [LibraryImport(Lib)] public static partial nint mg_ancestors(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial int mg_list_count(nint list);
    [LibraryImport(Lib)] public static partial MgNodeInfo* mg_list_items(nint list);
    [LibraryImport(Lib)] public static partial void mg_list_free(nint list);
    [LibraryImport(Lib)] public static partial nint mg_node_shares(nint engine, ulong handle);
    [LibraryImport(Lib)] public static partial int mg_shares_count(nint shares);
    [LibraryImport(Lib)] public static partial void mg_share_at(nint shares, int index, MgShareInfo* info);
    [LibraryImport(Lib)] public static partial void mg_shares_free(nint shares);
    [LibraryImport(Lib)] public static partial nint mg_cancel_token_create();
    [LibraryImport(Lib)] public static partial void mg_cancel_token_cancel(nint token);
    [LibraryImport(Lib)] public static partial void mg_cancel_token_free(nint token);

    // Session
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_login(nint engine, string email, string password, string? pin, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_fast_login(nint engine, string session, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_login_to_folder(nint engine, string link, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_fetch_nodes(nint engine, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_logout(nint engine, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_local_logout(nint engine, nint callback, nint context);
    [LibraryImport(Lib)] public static partial nint mg_dump_session(nint engine);
    [LibraryImport(Lib)] public static partial nint mg_my_email(nint engine);
    [LibraryImport(Lib)] public static partial int mg_is_logged_in(nint engine);
    [LibraryImport(Lib)] public static partial int mg_get_account_details(nint engine, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_get_user_attribute(nint engine, int type, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_mfa_check(nint engine, string email, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_mfa_get_code(nint engine, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_mfa_enable(nint engine, string pin, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_mfa_disable(nint engine, string pin, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_change_password(nint engine, string current, string next, string? pin, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_get_file_versions_option(nint engine, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_set_file_versions_option(nint engine, int disable, nint callback, nint context);

    // Node operations
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_create_folder(nint engine, string name, ulong parent, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_rename(nint engine, ulong handle, string name, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_move(nint engine, ulong handle, ulong parent, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_copy(nint engine, nint node, ulong parent, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_remove(nint engine, ulong handle, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_remove_version(nint engine, ulong handle, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_clean_rubbish_bin(nint engine, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_export(nint engine, ulong handle, long expires, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_disable_export(nint engine, ulong handle, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_encrypt_link(nint engine, string link, string password, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_decrypt_link(nint engine, string link, string password, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_share(nint engine, ulong handle, string email, int access, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_open_share_dialog(nint engine, ulong handle, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_set_label(nint engine, ulong handle, int label, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_set_favourite(nint engine, ulong handle, int favourite, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_favourites(nint engine, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_recent_actions(nint engine, int days, int maxNodes, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_get_folder_info(nint engine, ulong handle, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_restore_version(nint engine, ulong version, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_remove_versions(nint engine, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_public_node(nint engine, string link, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_folder_link_info(nint engine, string link, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_get_attribute(nint engine, nint node, int preview, string path, nint callback, nint context);
    [LibraryImport(Lib)] public static partial void mg_cancel_attribute(nint engine, nint node, int preview);

    // Contacts
    [LibraryImport(Lib)] public static partial nint mg_contacts_read(nint engine);
    [LibraryImport(Lib)] public static partial int mg_contacts_count(nint contacts);
    [LibraryImport(Lib)] public static partial void mg_contact_at(nint contacts, int index, MgContactInfo* info);
    [LibraryImport(Lib)] public static partial int mg_contact_requests_count(nint contacts);
    [LibraryImport(Lib)] public static partial void mg_contact_request_at(nint contacts, int index, MgContactRequestInfo* info);
    [LibraryImport(Lib)] public static partial void mg_contacts_free(nint contacts);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_invite_contact(nint engine, string email, int action, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_reply_contact_request(nint engine, ulong request, int action, nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_remove_contact(nint engine, string email, nint callback, nint context);

    // Transfers
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_start_download(nint engine, nint node, string localFolder, string? fileName, string? appData,
                                                int startFirst, nint token, int collisionCheck, int collisionResolution,
                                                nint callback, nint context);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_start_upload(nint engine, string localPath, ulong parent);
    [LibraryImport(Lib)] public static partial int mg_list_transfers(nint engine, nint callback, nint context);
    [LibraryImport(Lib)] public static partial void mg_cancel_transfer(nint engine, int tag);
    [LibraryImport(Lib)] public static partial void mg_pause_transfer(nint engine, int tag, int pause);
    [LibraryImport(Lib)] public static partial void mg_move_transfer_to_first(nint engine, int tag);
    [LibraryImport(Lib)] public static partial int mg_retry_transfer(nint engine, int tag);
    [LibraryImport(Lib)] public static partial void mg_forget_failed_transfer(nint engine, int tag);
    [LibraryImport(Lib)] public static partial int mg_pause_all(nint engine, int pause, nint callback, nint context);
    [LibraryImport(Lib)] public static partial void mg_set_limits(nint engine, int downloads, int uploads, long downloadLimit, long uploadLimit);
    [LibraryImport(Lib)] public static partial long mg_current_speed(nint engine, int upload);
    [LibraryImport(Lib)] public static partial long mg_bandwidth_overquota_delay(nint engine);

    // Streaming
    [LibraryImport(Lib)] public static partial int mg_http_server_start(nint engine);
    [LibraryImport(Lib)] public static partial void mg_http_server_stop(nint engine);
    [LibraryImport(Lib)] public static partial int mg_http_server_running(nint engine);
    [LibraryImport(Lib)] public static partial nint mg_http_server_link(nint engine, nint node);

    // Sync
    [LibraryImport(Lib)] public static partial nint mg_syncs_read(nint engine);
    [LibraryImport(Lib)] public static partial int mg_syncs_count(nint syncs);
    [LibraryImport(Lib)] public static partial void mg_sync_at(nint syncs, int index, MgSyncInfo* info);
    [LibraryImport(Lib)] public static partial void mg_syncs_free(nint syncs);
    [LibraryImport(Lib)] public static partial int mg_is_syncing(nint engine);
    [LibraryImport(Lib)] public static partial int mg_is_sync_stalled(nint engine);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_add_sync(nint engine, int type, string localPath, string? name, ulong remote, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_remove_sync(nint engine, ulong backupId, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_set_sync_running(nint engine, ulong backupId, int running, nint callback, nint context);
    [LibraryImport(Lib)] public static partial void mg_rescan_sync(nint engine, ulong backupId);
    [LibraryImport(Lib)] public static partial int mg_fetch_stalls(nint engine, nint callback, nint context);
    [LibraryImport(Lib)] public static partial int mg_stalls_count(nint stalls);
    [LibraryImport(Lib)] public static partial void mg_stall_at(nint stalls, int index, MgStallInfo* info);

    // Diagnostics
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mg_create_thumbnail(nint engine, string imagePath, string dstPath, int preview);
    [LibraryImport(Lib)] public static partial int mg_has_hardware_aes();
    [LibraryImport(Lib)] public static partial double mg_aes_ctr_throughput(int megabytes);
    [LibraryImport(Lib)] public static partial double mg_cbc_mac_throughput(int megabytes);

    // App lock (vault.cpp). 1 = success, 0 = failure. Access: 0 plain, 1 refused, 2 keyed.
    [LibraryImport(Lib)]
    public static partial int mg_vault_argon2id(byte* key, int keyLength, byte* password, int passwordLength, byte* salt,
                                                ulong operations, ulong memoryBytes);
    [LibraryImport(Lib)] public static partial int mg_vault_set_database_access(int access, byte* key, int keyLength);
    [LibraryImport(Lib)] public static partial int mg_vault_database_access();
}
