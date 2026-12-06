// SPDX-License-Identifier: GPL-3.0-only
//
// MegaGlass.Native: a flat C interface to the MEGA SDK for the C# app.
//
// The C# side calls these functions with P/Invoke. Conventions:
//  - Strings are UTF-8. A `const char*` that a function returns stays valid as long as the
//    object it came from (a node, or the request or transfer of a running callback). A `char*`
//    belongs to the caller, who frees it with mg_free.
//  - Node handles are the 64-bit MEGA handles; MG_INVALID_HANDLE means none.
//  - Calls that read the node tree take the engine lock: the app makes them on a background
//    thread, never on the UI thread.
//  - Callbacks run on SDK threads. They must copy what they need and return quickly.
//  - Functions that start a request return 0 when the request started; the callback then runs
//    exactly once with the result. Any other return value is an SDK error code (for example
//    MG_ENOENT for a node that no longer exists) and the callback never runs.
#pragma once

#include <stdint.h>

#ifdef MEGAGLASS_NATIVE_BUILD
#define MG_API __declspec(dllexport)
#else
#define MG_API __declspec(dllimport)
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define MG_INVALID_HANDLE UINT64_MAX

// SDK error codes that the app tests (MegaError::ErrorCodes).
enum {
    MG_OK = 0,
    MG_EINTERNAL = -1,
    MG_EARGS = -2,
    MG_EAGAIN = -3,
    MG_ENOENT = -9,
    MG_EACCESS = -11,
    MG_EEXIST = -12,
    MG_EINCOMPLETE = -13,
    MG_EKEY = -14,
    MG_ESID = -15,
    MG_EBLOCKED = -16,
    MG_EOVERQUOTA = -17,
    MG_ESSL = -23,
    MG_EMFAREQUIRED = -26,
};

typedef struct mg_engine mg_engine;
typedef struct mg_node mg_node;               // an owned copy of one node
typedef struct mg_list mg_list;               // an owned list of node snapshots
typedef struct mg_request mg_request;         // valid only inside a request callback
typedef struct mg_cancel_token mg_cancel_token;

MG_API void mg_free(void* pointer);
MG_API const char* mg_version(void);

// MARK: Engine events

enum mg_event_kind {
    MG_EVENT_NODES = 1,            // pairs (handle, parent) in `handles`; count < 0: reload all
    MG_EVENT_USERS = 2,
    MG_EVENT_CONTACT_REQUESTS = 3,
    MG_EVENT_ACCOUNT = 4,
    MG_EVENT_SDK_EVENT = 6,        // code: MegaEvent type, number, text
    MG_EVENT_REQUEST_FINISH = 7,   // code: request type, number: param type, error: error code
    MG_EVENT_TRANSFER_START = 8,   // transfer
    MG_EVENT_TRANSFER_UPDATE = 9,  // transfer
    MG_EVENT_TRANSFER_ERROR = 10,  // transfer, error: temporary error
    MG_EVENT_TRANSFER_FINISH = 11, // transfer, error
    MG_EVENT_SYNCS_CHANGED = 12,
    MG_EVENT_SYNC_STATS = 13,      // sync_stats
    MG_EVENT_SYNC_GLOBAL = 14,
};

// MegaEvent types the app handles.
enum { MG_SDK_EVENT_ACCOUNT_BLOCKED = 4, MG_SDK_EVENT_FATAL_ERROR = 17 };

typedef struct mg_transfer_info {
    int32_t tag;
    int32_t type;                  // 0 download, 1 upload
    int32_t state;                 // MegaTransfer::STATE_*
    int32_t stage;                 // MegaTransfer::STAGE_*
    int32_t folder_transfer_tag;
    int32_t flags;                 // MG_TRANSFER_*
    uint64_t node_handle;
    uint64_t parent_handle;
    int64_t total_bytes;
    int64_t transferred_bytes;
    int64_t speed;
    int32_t error_code;            // for MG_EVENT_TRANSFER_ERROR and MG_EVENT_TRANSFER_FINISH
    int32_t reserved;
    const char* path;
    const char* parent_path;
    const char* file_name;
    const char* app_data;
    const char* error_text;
} mg_transfer_info;

enum {
    MG_TRANSFER_FOLDER = 1 << 0,
    MG_TRANSFER_STREAMING = 1 << 1,
    MG_TRANSFER_SYNC = 1 << 2,     // two-way sync or backup
    MG_TRANSFER_FINISHED = 1 << 3,
};

typedef struct mg_sync_stats {
    uint64_t backup_id;
    int32_t scanning;
    int32_t syncing;
    int32_t folder_count;
    int32_t file_count;
    int32_t upload_count;
    int32_t download_count;
} mg_sync_stats;

typedef struct mg_event {
    int32_t kind;
    int32_t code;
    int64_t number;
    int32_t error;
    int32_t count;
    const char* text;
    const uint64_t* handles;
    const mg_transfer_info* transfer;
    const mg_sync_stats* sync_stats;
} mg_event;

typedef void (*mg_event_callback)(void* context, const mg_event* event);

// MARK: Engine

/// Makes an SDK instance. `worker_threads`: threads for chunk encryption and MAC (1-8).
/// `make_thumbnails`: the engine makes thumbnails and previews of uploaded photos, videos and
/// PDFs with Windows Imaging Component and the Windows shell. The callback gets all global,
/// transfer and sync events of the engine until mg_engine_destroy.
MG_API mg_engine* mg_engine_create(const char* user_agent, const char* base_path, int32_t worker_threads,
                                   int32_t make_thumbnails, mg_event_callback callback, void* context);
/// Stops the callbacks; later events are dropped. Returns at once.
MG_API void mg_engine_detach(mg_engine* engine);
/// Deletes the SDK instance. Blocks until its threads stop: not on the UI thread.
MG_API void mg_engine_destroy(mg_engine* engine);

/// Gives the local name of each file and folder inside a folder download, from its node name.
/// For all engines; set it once, before the first download. Called on SDK threads; returns a
/// string allocated with mg_alloc_string (or null to keep the name).
typedef char* (*mg_name_filter)(const char* name);
MG_API void mg_set_folder_download_name_filter(mg_name_filter filter);
MG_API char* mg_alloc_string(const char* utf8);

/// Extensions (".jpg.png.") that the engines make thumbnails and previews for.
MG_API const char* mg_thumbnail_extensions(void);

// MARK: Requests

/// `finished`: 0 for a progress update, 1 for the result. `error_text` can be null.
typedef void (*mg_request_callback)(void* context, const mg_request* request, int32_t finished,
                                    int32_t error_code, const char* error_text);

MG_API int32_t mg_request_type(const mg_request* request);
MG_API const char* mg_request_link(const mg_request* request);
MG_API const char* mg_request_text(const mg_request* request);
MG_API const char* mg_request_name(const mg_request* request);
MG_API const char* mg_request_email(const mg_request* request);
MG_API const char* mg_request_password(const mg_request* request);
MG_API const char* mg_request_session_key(const mg_request* request);
MG_API int64_t mg_request_number(const mg_request* request);
MG_API int32_t mg_request_flag(const mg_request* request);
MG_API int32_t mg_request_param_type(const mg_request* request);
MG_API uint64_t mg_request_node_handle(const mg_request* request);
MG_API uint64_t mg_request_parent_handle(const mg_request* request);
MG_API int64_t mg_request_total_bytes(const mg_request* request);
MG_API int64_t mg_request_transferred_bytes(const mg_request* request);
/// The node of a file link (publicNode), as an owned copy, or null.
MG_API mg_node* mg_request_public_node(const mg_request* request);
/// Handles of the request (favourites). Writes up to `capacity`; returns the count.
MG_API int32_t mg_request_handles(const mg_request* request, uint64_t* handles, int32_t capacity);

typedef struct mg_folder_info {
    int64_t current_size;
    int64_t versions_size;
    int32_t files;
    int32_t folders;
    int32_t versions;
    int32_t reserved;
} mg_folder_info;
MG_API int32_t mg_request_folder_info(const mg_request* request, mg_folder_info* info);

typedef struct mg_account_details {
    int32_t pro_level;            // MegaAccountDetails::ACCOUNT_TYPE_*
    int32_t reserved;
    int64_t storage_used;
    int64_t storage_max;
    int64_t transfer_used;
    int64_t transfer_max;
    int64_t versions_used;
    int64_t pro_expiration;        // Unix time, 0: none
    int64_t cloud_used;
    int64_t rubbish_used;
    int64_t backups_used;
} mg_account_details;
/// Account details of a getAccountDetails request; the engine gives the per-root usage.
MG_API int32_t mg_request_account_details(const mg_request* request, mg_engine* engine, mg_account_details* details);

/// The nodes of a recent actions request, newest bucket first, without repeats.
MG_API mg_list* mg_request_recent_nodes(const mg_request* request);

// MARK: Nodes

enum {
    MG_NODE_FILE = 1 << 0,
    MG_NODE_FOLDER = 1 << 1,
    MG_NODE_HAS_THUMBNAIL = 1 << 2,
    MG_NODE_HAS_PREVIEW = 1 << 3,
    MG_NODE_FAVOURITE = 1 << 4,
    MG_NODE_EXPORTED = 1 << 5,
    MG_NODE_OUTSHARE = 1 << 6,
    MG_NODE_INSHARE = 1 << 7,
    MG_NODE_TAKEN_DOWN = 1 << 8,
    MG_NODE_IN_RUBBISH = 1 << 9,   // only from mg_node_snapshot with an engine
};

// MegaNode types.
enum { MG_TYPE_FILE = 0, MG_TYPE_FOLDER = 1, MG_TYPE_ROOT = 2, MG_TYPE_VAULT = 3, MG_TYPE_RUBBISH = 4 };

typedef struct mg_node_info {
    uint64_t handle;
    uint64_t parent_handle;
    uint64_t restore_handle;
    int64_t size;                  // a file's size; a folder's tree size when the listing asked for it
    int64_t created;               // Unix time
    int64_t modified;              // Unix time
    uint64_t fingerprint;          // FNV-1a 64 of the SDK fingerprint, 0 when the node has none
    int32_t type;                  // MG_TYPE_*
    int32_t flags;                 // MG_NODE_*
    int32_t label;
    int32_t duration;              // seconds, -1 unknown
    int32_t width;                 // video pixels, -1 unknown
    int32_t height;                // video pixels, -1 unknown
    const char* name;
} mg_node_info;

/// An owned copy of a node of the engine, or null.
MG_API mg_node* mg_node_get(mg_engine* engine, uint64_t handle);
/// A copy of a node of a folder link that another engine can download or import, or null.
MG_API mg_node* mg_node_authorize(mg_engine* link_engine, uint64_t handle);
MG_API void mg_node_free(mg_node* node);
MG_API void mg_node_snapshot(const mg_node* node, mg_node_info* info);
/// The special roots: MG_TYPE_ROOT, MG_TYPE_VAULT or MG_TYPE_RUBBISH.
MG_API uint64_t mg_root_handle(mg_engine* engine, int32_t type);
MG_API int32_t mg_is_in_rubbish(mg_engine* engine, uint64_t handle);
/// The expiry of the public link of a node (Unix time): 0 for none, -1 when it has no link.
MG_API int64_t mg_link_expiry(mg_engine* engine, uint64_t handle);
/// MegaShare access level of the account for a node (-1 unknown, 0 read, 1 read/write, 2 full, 3 owner).
MG_API int32_t mg_access_level(mg_engine* engine, uint64_t handle);
MG_API int64_t mg_tree_size(mg_engine* engine, uint64_t handle);
MG_API int32_t mg_version_count(mg_engine* engine, uint64_t handle);
/// The cloud path ("/Folder/File"), or null.
MG_API char* mg_node_path(mg_engine* engine, uint64_t handle);

// Lists. `order`: MegaApi::ORDER_*. `folder_sizes`: compute the tree size of folders.
MG_API mg_list* mg_children(mg_engine* engine, uint64_t parent, int32_t order, int32_t folder_sizes);
/// Search. `parent` MG_INVALID_HANDLE: the Cloud Drive, Backups and incoming shares (not the Rubbish Bin).
MG_API mg_list* mg_search(mg_engine* engine, const char* term, uint64_t parent, int32_t order,
                          mg_cancel_token* token, int32_t folder_sizes);
MG_API mg_list* mg_in_shares(mg_engine* engine, int32_t folder_sizes);
/// The shared folders of the account, each once.
MG_API mg_list* mg_out_shares(mg_engine* engine, int32_t order, int32_t folder_sizes);
MG_API mg_list* mg_public_links(mg_engine* engine, int32_t order, int32_t folder_sizes);
MG_API mg_list* mg_versions(mg_engine* engine, uint64_t handle);
MG_API mg_list* mg_nodes_for_handles(mg_engine* engine, const uint64_t* handles, int32_t count, int32_t folder_sizes);
/// The chain from the node to its root, the node first. Stops after an incoming share root.
MG_API mg_list* mg_ancestors(mg_engine* engine, uint64_t handle);
MG_API int32_t mg_list_count(const mg_list* list);
MG_API const mg_node_info* mg_list_items(const mg_list* list);
MG_API void mg_list_free(mg_list* list);

/// The users of a folder share: email, access, pending. Returns the count; read with
/// mg_share_at, then free with mg_list_free.
typedef struct mg_share_info {
    const char* email;
    int32_t access;
    int32_t pending;
} mg_share_info;
typedef struct mg_shares mg_shares;
MG_API mg_shares* mg_node_shares(mg_engine* engine, uint64_t handle);
MG_API int32_t mg_shares_count(const mg_shares* shares);
MG_API void mg_share_at(const mg_shares* shares, int32_t index, mg_share_info* info);
MG_API void mg_shares_free(mg_shares* shares);

MG_API mg_cancel_token* mg_cancel_token_create(void);
MG_API void mg_cancel_token_cancel(mg_cancel_token* token);
MG_API void mg_cancel_token_free(mg_cancel_token* token);

// MARK: Session

MG_API int32_t mg_login(mg_engine* engine, const char* email, const char* password, const char* pin,
                        mg_request_callback callback, void* context);
MG_API int32_t mg_fast_login(mg_engine* engine, const char* session, mg_request_callback callback, void* context);
MG_API int32_t mg_login_to_folder(mg_engine* engine, const char* link, mg_request_callback callback, void* context);
MG_API int32_t mg_fetch_nodes(mg_engine* engine, mg_request_callback callback, void* context);
MG_API int32_t mg_logout(mg_engine* engine, mg_request_callback callback, void* context);
MG_API int32_t mg_local_logout(mg_engine* engine, mg_request_callback callback, void* context);
MG_API char* mg_dump_session(mg_engine* engine);
MG_API char* mg_my_email(mg_engine* engine);
MG_API int32_t mg_is_logged_in(mg_engine* engine);
MG_API int32_t mg_get_account_details(mg_engine* engine, mg_request_callback callback, void* context);
/// MegaApi::USER_ATTR_FIRSTNAME (1) or USER_ATTR_LASTNAME (2) of the account.
MG_API int32_t mg_get_user_attribute(mg_engine* engine, int32_t type, mg_request_callback callback, void* context);
MG_API int32_t mg_mfa_check(mg_engine* engine, const char* email, mg_request_callback callback, void* context);
MG_API int32_t mg_mfa_get_code(mg_engine* engine, mg_request_callback callback, void* context);
MG_API int32_t mg_mfa_enable(mg_engine* engine, const char* pin, mg_request_callback callback, void* context);
MG_API int32_t mg_mfa_disable(mg_engine* engine, const char* pin, mg_request_callback callback, void* context);
MG_API int32_t mg_change_password(mg_engine* engine, const char* current, const char* next, const char* pin,
                                  mg_request_callback callback, void* context);
MG_API int32_t mg_get_file_versions_option(mg_engine* engine, mg_request_callback callback, void* context);
MG_API int32_t mg_set_file_versions_option(mg_engine* engine, int32_t disable, mg_request_callback callback, void* context);

// MARK: Node operations

MG_API int32_t mg_create_folder(mg_engine* engine, const char* name, uint64_t parent,
                                mg_request_callback callback, void* context);
MG_API int32_t mg_rename(mg_engine* engine, uint64_t handle, const char* name, mg_request_callback callback, void* context);
MG_API int32_t mg_move(mg_engine* engine, uint64_t handle, uint64_t parent, mg_request_callback callback, void* context);
/// Copies a node (of this engine, a file link or an authorized folder link node) into the account.
MG_API int32_t mg_copy(mg_engine* engine, const mg_node* node, uint64_t parent, mg_request_callback callback, void* context);
MG_API int32_t mg_remove(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context);
/// Deletes one older version of a file. mg_remove also deletes all versions before it.
MG_API int32_t mg_remove_version(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context);
MG_API int32_t mg_clean_rubbish_bin(mg_engine* engine, mg_request_callback callback, void* context);
/// `expires`: Unix time, 0 for none. The link is in mg_request_link.
MG_API int32_t mg_export(mg_engine* engine, uint64_t handle, int64_t expires, mg_request_callback callback, void* context);
MG_API int32_t mg_disable_export(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context);
/// The protected link is in mg_request_text.
MG_API int32_t mg_encrypt_link(mg_engine* engine, const char* link, const char* password,
                               mg_request_callback callback, void* context);
MG_API int32_t mg_decrypt_link(mg_engine* engine, const char* link, const char* password,
                               mg_request_callback callback, void* context);
/// `access`: MegaShare::ACCESS_* (-1 removes the share).
MG_API int32_t mg_share(mg_engine* engine, uint64_t handle, const char* email, int32_t access,
                        mg_request_callback callback, void* context);
/// Makes the share key of a folder that has none. Call it before a new share.
MG_API int32_t mg_open_share_dialog(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context);
/// `label` 0 resets it.
MG_API int32_t mg_set_label(mg_engine* engine, uint64_t handle, int32_t label, mg_request_callback callback, void* context);
MG_API int32_t mg_set_favourite(mg_engine* engine, uint64_t handle, int32_t favourite,
                                mg_request_callback callback, void* context);
/// The handles are in mg_request_handles.
MG_API int32_t mg_favourites(mg_engine* engine, mg_request_callback callback, void* context);
MG_API int32_t mg_recent_actions(mg_engine* engine, int32_t days, int32_t max_nodes, mg_request_callback callback, void* context);
MG_API int32_t mg_get_folder_info(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context);
MG_API int32_t mg_restore_version(mg_engine* engine, uint64_t version, mg_request_callback callback, void* context);
MG_API int32_t mg_remove_versions(mg_engine* engine, mg_request_callback callback, void* context);
/// The node of a file link is in mg_request_public_node.
MG_API int32_t mg_public_node(mg_engine* engine, const char* link, mg_request_callback callback, void* context);
/// Name (mg_request_text) and size (mg_request_folder_info) of a folder link.
MG_API int32_t mg_folder_link_info(mg_engine* engine, const char* link, mg_request_callback callback, void* context);
/// `preview` 0: the 240 px thumbnail, 1: the 1000 px preview.
MG_API int32_t mg_get_attribute(mg_engine* engine, const mg_node* node, int32_t preview, const char* path,
                                mg_request_callback callback, void* context);
MG_API void mg_cancel_attribute(mg_engine* engine, const mg_node* node, int32_t preview);

// MARK: Contacts

typedef struct mg_contact_info {
    uint64_t handle;
    const char* email;
    int32_t visibility;            // MegaUser::VISIBILITY_*
    int32_t reserved;
} mg_contact_info;
typedef struct mg_contact_request_info {
    uint64_t handle;
    const char* source_email;
    const char* target_email;
    const char* message;
    int64_t created;
    int32_t outgoing;
    int32_t reserved;
} mg_contact_request_info;
typedef struct mg_contacts mg_contacts;
/// Contacts, incoming requests and outgoing requests, read together.
MG_API mg_contacts* mg_contacts_read(mg_engine* engine);
MG_API int32_t mg_contacts_count(const mg_contacts* contacts);
MG_API void mg_contact_at(const mg_contacts* contacts, int32_t index, mg_contact_info* info);
MG_API int32_t mg_contact_requests_count(const mg_contacts* contacts);
MG_API void mg_contact_request_at(const mg_contacts* contacts, int32_t index, mg_contact_request_info* info);
MG_API void mg_contacts_free(mg_contacts* contacts);
/// `action`: MegaContactRequest::INVITE_ACTION_* (0 add, 1 delete, 2 remind).
MG_API int32_t mg_invite_contact(mg_engine* engine, const char* email, int32_t action,
                                 mg_request_callback callback, void* context);
/// `action`: MegaContactRequest::REPLY_ACTION_* (0 accept, 1 deny, 2 ignore).
MG_API int32_t mg_reply_contact_request(mg_engine* engine, uint64_t request, int32_t action,
                                        mg_request_callback callback, void* context);
MG_API int32_t mg_remove_contact(mg_engine* engine, const char* email, mg_request_callback callback, void* context);

// MARK: Transfers

typedef void (*mg_transfer_callback)(void* context, const mg_transfer_info* transfer, int32_t finished);

/// `collision_check`: MegaTransfer::COLLISION_CHECK_* (1 assume same, 3 fingerprint, 5 assume different).
/// `collision_resolution`: MegaTransfer::COLLISION_RESOLUTION_* (1 overwrite, 2 new with (N)).
/// `callback` (optional) gets this transfer's updates and its finish, as well as the engine events.
MG_API int32_t mg_start_download(mg_engine* engine, const mg_node* node, const char* local_folder,
                                 const char* file_name, const char* app_data, int32_t start_first,
                                 mg_cancel_token* token, int32_t collision_check, int32_t collision_resolution,
                                 mg_transfer_callback callback, void* context);
MG_API int32_t mg_start_upload(mg_engine* engine, const char* local_path, uint64_t parent);
/// Transfers of the engine (resumed from its cache at login). Writes up to `capacity`;
/// `callback` gets each one with finished 0. Returns the count.
MG_API int32_t mg_list_transfers(mg_engine* engine, mg_transfer_callback callback, void* context);
MG_API void mg_cancel_transfer(mg_engine* engine, int32_t tag);
MG_API void mg_pause_transfer(mg_engine* engine, int32_t tag, int32_t pause);
MG_API void mg_move_transfer_to_first(mg_engine* engine, int32_t tag);
/// Starts a failed transfer again (the engine keeps the last 500 failed ones). 0 when it started.
MG_API int32_t mg_retry_transfer(mg_engine* engine, int32_t tag);
MG_API void mg_forget_failed_transfer(mg_engine* engine, int32_t tag);
MG_API int32_t mg_pause_all(mg_engine* engine, int32_t pause, mg_request_callback callback, void* context);
MG_API void mg_set_limits(mg_engine* engine, int32_t download_connections, int32_t upload_connections,
                          int64_t download_bytes_per_second, int64_t upload_bytes_per_second);
MG_API int64_t mg_current_speed(mg_engine* engine, int32_t upload);
/// Seconds until the transfer quota allows downloads again; 0 when it is not used up.
MG_API int64_t mg_bandwidth_overquota_delay(mg_engine* engine);

// MARK: Streaming

/// Starts the local HTTP server (restricted to links that the engine made) on a free port
/// from 47810 to 47820. Returns 1 when it runs.
MG_API int32_t mg_http_server_start(mg_engine* engine);
MG_API void mg_http_server_stop(mg_engine* engine);
MG_API int32_t mg_http_server_running(mg_engine* engine);
/// A local URL that streams the node, or null.
MG_API char* mg_http_server_link(mg_engine* engine, const mg_node* node);
/// Removes the parts of streamed media that the engine keeps on disk. Returns at once.
MG_API void mg_clear_stream_cache(mg_engine* engine);

// MARK: Sync and backup

typedef struct mg_sync_info {
    uint64_t backup_id;
    uint64_t remote_handle;
    const char* name;
    const char* local_path;
    const char* remote_path;
    int32_t type;                  // 3 two-way, 4 backup
    int32_t run_state;             // MegaSync::RUNSTATE_*
    int32_t error;
    int32_t warning;
    const char* error_text;
} mg_sync_info;
typedef struct mg_syncs mg_syncs;
MG_API mg_syncs* mg_syncs_read(mg_engine* engine);
MG_API int32_t mg_syncs_count(const mg_syncs* syncs);
MG_API void mg_sync_at(const mg_syncs* syncs, int32_t index, mg_sync_info* info);
MG_API void mg_syncs_free(mg_syncs* syncs);
MG_API int32_t mg_is_syncing(mg_engine* engine);
MG_API int32_t mg_is_sync_stalled(mg_engine* engine);
/// For a backup, the SDK makes the remote folder in Backups/<device name>; `remote` is ignored.
/// Sets the device name and the "My backups" folder first when the account has none.
MG_API int32_t mg_add_sync(mg_engine* engine, int32_t type, const char* local_path, const char* name,
                           uint64_t remote, mg_request_callback callback, void* context);
MG_API int32_t mg_remove_sync(mg_engine* engine, uint64_t backup_id, mg_request_callback callback, void* context);
MG_API int32_t mg_set_sync_running(mg_engine* engine, uint64_t backup_id, int32_t running,
                                   mg_request_callback callback, void* context);
MG_API void mg_rescan_sync(mg_engine* engine, uint64_t backup_id);
MG_API char* mg_sync_error_text(int32_t error);

typedef struct mg_stall_info {
    int32_t reason;
    int32_t detected_cloud_side;
    int32_t problem_count;
    int32_t local_count;
    int32_t cloud_count;
    int32_t reserved;
    const int32_t* problems;
    const char* const* local_paths;
    const char* const* cloud_paths;
} mg_stall_info;
typedef struct mg_stalls mg_stalls;
typedef void (*mg_stalls_callback)(void* context, const mg_stalls* stalls);
/// The callback gets the list (valid during the call), also when it is empty; NULL when the read failed.
MG_API int32_t mg_fetch_stalls(mg_engine* engine, mg_stalls_callback callback, void* context);
MG_API int32_t mg_stalls_count(const mg_stalls* stalls);
MG_API void mg_stall_at(const mg_stalls* stalls, int32_t index, mg_stall_info* info);

// MARK: App lock

/// What the engines can do with their databases. The app lock sets it.
enum {
    MG_DATABASE_PLAIN = 0,   // no app lock: the databases have no encryption
    MG_DATABASE_REFUSED = 1, // the app lock is on and locked: no database opens (the state at start)
    MG_DATABASE_KEYED = 2,   // each database is encrypted with the key (ChaCha20-Poly1305 for each page)
};

/// Argon2id version 1.3 (libsodium). Writes `key_length` (16-64) key bytes to `key`. The salt
/// has 16 bytes. 1 when done; 0 when a parameter is out of range or the memory is not
/// available. Blocking, and slow by design: not on the UI thread.
MG_API int32_t mg_vault_argon2id(uint8_t* key, int32_t key_length, const uint8_t* password, int32_t password_length,
                                 const uint8_t* salt, uint64_t operations, uint64_t memory_bytes);
/// Applies to each database that an engine opens after the call. `key` has 32 bytes and is
/// used only with MG_DATABASE_KEYED; the library keeps its own copy in locked memory. 1 when
/// done; 0 (and all databases are refused) when the key or the access value is not correct.
MG_API int32_t mg_vault_set_database_access(int32_t access, const uint8_t* key, int32_t key_length);
MG_API int32_t mg_vault_database_access(void);

// MARK: Diagnostics

/// Makes the 240 px thumbnail (or the 1000 px preview) of a local file as an upload would, with
/// the graphics processor of an engine that makes thumbnails. Blocking. 1 when it wrote `dst_path`.
MG_API int32_t mg_create_thumbnail(mg_engine* engine, const char* image_path, const char* dst_path, int32_t preview);

/// 1 when Crypto++ uses the AES-NI instructions.
MG_API int32_t mg_has_hardware_aes(void);
/// AES-128-CTR throughput in MB/s (file content cipher of MEGA).
MG_API double mg_aes_ctr_throughput(int32_t megabytes);
/// AES-128 CBC-MAC throughput in MB/s (chunk MAC of MEGA).
MG_API double mg_cbc_mac_throughput(int32_t megabytes);

#ifdef __cplusplus
}
#endif
