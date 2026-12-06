// SPDX-License-Identifier: GPL-3.0-only
//
// The flat C interface of megaglass.h over the MEGA SDK C++ API.

#include "bridge.h"
#include "gfx.h"

#include <mega/version.h>

#include <algorithm>
#include <chrono>
#include <cstdlib>
#include <set>

#include <cryptopp/aes.h>
#include <cryptopp/cbcmac.h>
#include <cryptopp/cpu.h>
#include <cryptopp/modes.h>

#define WIN32_LEAN_AND_MEAN
#include <windows.h>

using namespace mega;

namespace megaglass {

char* duplicate(const char* value)
{
    if (!value) return nullptr;
    size_t size = std::strlen(value) + 1;
    auto* copy = static_cast<char*>(std::malloc(size));
    if (copy) std::memcpy(copy, value, size);
    return copy;
}

char* adopt(char* sdkString)
{
    std::unique_ptr<char[]> owned(sdkString);
    return duplicate(sdkString);
}

namespace {

MegaNode* nodeOf(mg_engine* engine, uint64_t handle)
{
    return engine && engine->api && handle != MG_INVALID_HANDLE ? engine->api->getNodeByHandle(handle) : nullptr;
}

MegaRequestListener* listener(mg_request_callback callback, void* context)
{
    return callback ? new RequestListener(callback, context) : nullptr;
}

/// Reports a failure that happened before the request reached the SDK, as the SDK would.
void fail(mg_request_callback callback, void* context, int code, const char* text)
{
    if (callback) callback(context, nullptr, 1, code, text);
}

// Folder download names: the app gives the local name of each item.
std::atomic<mg_name_filter> nameFilter{nullptr};

std::string filteredName(const std::string& name)
{
    mg_name_filter filter = nameFilter.load();
    if (!filter) return name;
    char* result = filter(name.c_str());
    if (!result) return name;
    std::string value(result);
    std::free(result);
    return value.empty() ? name : value;
}

/// The computer name, for the device name of syncs and backups.
std::string computerName()
{
    wchar_t buffer[256];
    DWORD size = 256;
    if (!GetComputerNameExW(ComputerNamePhysicalDnsHostname, buffer, &size) || size == 0) return "Windows PC";
    int bytes = WideCharToMultiByte(CP_UTF8, 0, buffer, (int)size, nullptr, 0, nullptr, nullptr);
    std::string name(bytes, '\0');
    WideCharToMultiByte(CP_UTF8, 0, buffer, (int)size, name.data(), bytes, nullptr, nullptr);
    return name;
}

constexpr size_t kFailedLimit = 500;

} // namespace

// MARK: Listeners

void RequestListener::onRequestUpdate(MegaApi*, MegaRequest* request)
{
    mCallback(mContext, reinterpret_cast<const mg_request*>(request), 0, MG_OK, nullptr);
}

void RequestListener::onRequestFinish(MegaApi*, MegaRequest* request, MegaError* error)
{
    int code = error ? error->getErrorCode() : MG_OK;
    const char* text = nullptr;
    std::unique_ptr<const char[]> syncText;
    if (error && error->getSyncError() != MegaSync::NO_SYNC_ERROR)
    {
        syncText.reset(MegaSync::getMegaSyncErrorCode(error->getSyncError()));
        text = syncText.get();
    }
    else if (code != MG_OK && error)
    {
        text = error->getErrorString();
    }
    mCallback(mContext, reinterpret_cast<const mg_request*>(request), 1, code, text);
    delete this;
}

void EngineListener::simple(int kind)
{
    mg_event event{};
    event.kind = kind;
    mEngine->emit(event);
}

void EngineListener::onRequestFinish(MegaApi*, MegaRequest* request, MegaError* error)
{
    // Only logouts matter here: the engine logs out by itself when MEGA ends the session.
    if (request->getType() != MegaRequest::TYPE_LOGOUT && error->getErrorCode() != MegaError::API_ESID) return;
    mg_event event{};
    event.kind = MG_EVENT_REQUEST_FINISH;
    event.code = request->getType();
    event.number = request->getParamType();
    event.error = error->getErrorCode();
    mEngine->emit(event);
}

void EngineListener::transfer(int kind, MegaTransfer* transfer, MegaError* error)
{
    mg_transfer_info info{};
    describe(transfer, error, kind == MG_EVENT_TRANSFER_FINISH, info);
    mg_event event{};
    event.kind = kind;
    event.code = transfer->getTag();
    event.error = info.error_code;
    event.transfer = &info;
    mEngine->emit(event);
}

void EngineListener::onTransferStart(MegaApi*, MegaTransfer* t) { transfer(MG_EVENT_TRANSFER_START, t, nullptr); }
void EngineListener::onTransferUpdate(MegaApi*, MegaTransfer* t) { transfer(MG_EVENT_TRANSFER_UPDATE, t, nullptr); }

void EngineListener::onTransferTemporaryError(MegaApi*, MegaTransfer* t, MegaError* error)
{
    transfer(MG_EVENT_TRANSFER_ERROR, t, error);
}

void EngineListener::onTransferFinish(MegaApi*, MegaTransfer* t, MegaError* error)
{
    if (error->getErrorCode() != MegaError::API_OK && isListed(t))
    {
        std::lock_guard<std::mutex> guard(mEngine->failedLock);
        if (mEngine->failed.emplace(t->getTag(), std::unique_ptr<MegaTransfer>(t->copy())).second)
        {
            mEngine->failedOrder.push_back(t->getTag());
        }
        while (mEngine->failedOrder.size() > kFailedLimit)
        {
            mEngine->failed.erase(mEngine->failedOrder.front());
            mEngine->failedOrder.pop_front();
        }
    }
    transfer(MG_EVENT_TRANSFER_FINISH, t, error);
}

void EngineListener::onUsersUpdate(MegaApi*, MegaUserList*) { simple(MG_EVENT_USERS); }
void EngineListener::onAccountUpdate(MegaApi*) { simple(MG_EVENT_ACCOUNT); }
void EngineListener::onContactRequestsUpdate(MegaApi*, MegaContactRequestList*) { simple(MG_EVENT_CONTACT_REQUESTS); }

void EngineListener::onNodesUpdate(MegaApi*, MegaNodeList* nodes)
{
    mg_event event{};
    event.kind = MG_EVENT_NODES;
    if (!nodes)
    {
        event.count = -1;
        mEngine->emit(event);
        return;
    }
    std::vector<uint64_t> pairs;
    pairs.reserve(static_cast<size_t>(nodes->size()) * 2);
    for (int i = 0; i < nodes->size(); i++)
    {
        MegaNode* node = nodes->get(i);
        if (!node) continue;
        pairs.push_back(node->getHandle());
        pairs.push_back(node->getParentHandle());
    }
    event.count = static_cast<int32_t>(pairs.size() / 2);
    event.handles = pairs.data();
    mEngine->emit(event);
}

void EngineListener::onEvent(MegaApi*, MegaEvent* sdkEvent)
{
    mg_event event{};
    event.kind = MG_EVENT_SDK_EVENT;
    event.code = sdkEvent->getType();
    event.number = sdkEvent->getNumber();
    event.text = sdkEvent->getText();
    mEngine->emit(event);
}

void EngineListener::onSyncAdded(MegaApi*, MegaSync*) { simple(MG_EVENT_SYNCS_CHANGED); }
void EngineListener::onSyncDeleted(MegaApi*, MegaSync*) { simple(MG_EVENT_SYNCS_CHANGED); }
void EngineListener::onSyncStateChanged(MegaApi*, MegaSync*) { simple(MG_EVENT_SYNCS_CHANGED); }
void EngineListener::onSyncRemoteRootChanged(MegaApi*, MegaSync*) { simple(MG_EVENT_SYNCS_CHANGED); }
void EngineListener::onGlobalSyncStateChanged(MegaApi*) { simple(MG_EVENT_SYNC_GLOBAL); }

void EngineListener::onSyncStatsUpdated(MegaApi*, MegaSyncStats* stats)
{
    mg_sync_stats value{};
    value.backup_id = stats->getBackupId();
    value.scanning = stats->isScanning();
    value.syncing = stats->isSyncing();
    value.folder_count = stats->getFolderCount();
    value.file_count = stats->getFileCount();
    value.upload_count = stats->getUploadCount();
    value.download_count = stats->getDownloadCount();
    mg_event event{};
    event.kind = MG_EVENT_SYNC_STATS;
    event.sync_stats = &value;
    mEngine->emit(event);
}

// MARK: Snapshots

/// FNV-1a 64 bit. Never 0: 0 means "no fingerprint".
static uint64_t fnv1a64(const char* text)
{
    uint64_t hash = 14695981039346656037ULL;
    for (; *text; ++text)
    {
        hash ^= static_cast<unsigned char>(*text);
        hash *= 1099511628211ULL;
    }
    return hash ? hash : 1;
}

void snapshot(MegaApi* api, MegaNode* node, mg_node_info& info, bool folderSize)
{
    info.handle = node->getHandle();
    info.parent_handle = node->getParentHandle();
    info.restore_handle = node->getRestoreHandle();
    info.type = node->getType();
    bool folder = node->isFolder();
    info.size = folder ? (folderSize && api ? api->getSize(node) : 0) : node->getSize();
    info.created = node->getCreationTime();
    info.modified = node->getModificationTime();
    const char* fp = node->getFingerprint();  // the node keeps it
    info.fingerprint = fp && *fp ? fnv1a64(fp) : 0;
    info.label = node->getLabel();
    info.duration = node->getDuration();
    info.width = node->getWidth();
    info.height = node->getHeight();
    int flags = folder ? MG_NODE_FOLDER : MG_NODE_FILE;
    if (node->hasThumbnail()) flags |= MG_NODE_HAS_THUMBNAIL;
    if (node->hasPreview()) flags |= MG_NODE_HAS_PREVIEW;
    if (node->isFavourite()) flags |= MG_NODE_FAVOURITE;
    if (node->isExported()) flags |= MG_NODE_EXPORTED;
    if (node->isOutShare()) flags |= MG_NODE_OUTSHARE;
    if (node->isInShare()) flags |= MG_NODE_INSHARE;
    if (node->isTakenDown()) flags |= MG_NODE_TAKEN_DOWN;
    info.flags = flags;
    info.name = node->getName();
}

bool isListed(MegaTransfer* transfer)
{
    const char* appData = transfer->getAppData();
    return transfer->getFolderTransferTag() <= 0 && !transfer->isStreamingTransfer()
        && !(appData && std::strcmp(appData, kPreviewAppData) == 0)
        && !transfer->isSyncTransfer() && !transfer->isBackupTransfer();
}

void describe(MegaTransfer* transfer, MegaError* error, bool finished, mg_transfer_info& info)
{
    info.tag = transfer->getTag();
    info.type = transfer->getType() == MegaTransfer::TYPE_UPLOAD ? 1 : 0;
    info.state = transfer->getState();
    info.stage = static_cast<int32_t>(transfer->getStage());
    info.folder_transfer_tag = transfer->getFolderTransferTag();
    int flags = 0;
    if (transfer->isFolderTransfer()) flags |= MG_TRANSFER_FOLDER;
    if (transfer->isStreamingTransfer()) flags |= MG_TRANSFER_STREAMING;
    if (transfer->isSyncTransfer() || transfer->isBackupTransfer()) flags |= MG_TRANSFER_SYNC;
    if (finished) flags |= MG_TRANSFER_FINISHED;
    info.flags = flags;
    info.node_handle = transfer->getNodeHandle();
    info.parent_handle = transfer->getParentHandle();
    info.total_bytes = transfer->getTotalBytes();
    info.transferred_bytes = transfer->getTransferredBytes();
    info.speed = transfer->getSpeed();
    info.error_code = error ? error->getErrorCode() : MG_OK;
    info.error_text = error && error->getErrorCode() != MegaError::API_OK ? error->getErrorString() : nullptr;
    info.path = transfer->getPath();
    info.parent_path = transfer->getParentPath();
    info.file_name = transfer->getFileName();
    info.app_data = transfer->getAppData();
}

} // namespace megaglass

using namespace megaglass;

void mg_engine::emit(const mg_event& event)
{
    std::lock_guard<std::mutex> guard(callbackLock);
    if (callback) callback(context, &event);
}

void mg_list::add(MegaApi* api, MegaNode* node, bool folderSizes)
{
    mg_node_info info{};
    snapshot(api, node, info, folderSizes);
    offsets.push_back(names.size());
    const char* name = node->getName();
    names.append(name ? name : "");
    names.push_back('\0');
    info.name = nullptr;
    items.push_back(info);
}

void mg_list::seal()
{
    for (size_t i = 0; i < items.size(); i++) items[i].name = names.data() + offsets[i];
}

namespace {

mg_list* listOf(MegaApi* api, MegaNodeList* nodes, bool folderSizes, bool skipRubbish = false)
{
    std::unique_ptr<MegaNodeList> owned(nodes);
    auto* list = new mg_list();
    if (nodes)
    {
        list->items.reserve(static_cast<size_t>(nodes->size()));
        for (int i = 0; i < nodes->size(); i++)
        {
            MegaNode* node = nodes->get(i);
            if (node && !(skipRubbish && api->isInRubbish(node))) list->add(api, node, folderSizes);
        }
    }
    list->seal();
    return list;
}

} // namespace

// MARK: Basics

extern "C" {

MG_API void mg_free(void* pointer) { std::free(pointer); }

MG_API char* mg_alloc_string(const char* utf8) { return duplicate(utf8); }

MG_API const char* mg_version(void)
{
    static const std::string version = std::to_string(MEGA_MAJOR_VERSION) + "." + std::to_string(MEGA_MINOR_VERSION) + "."
        + std::to_string(MEGA_MICRO_VERSION);
    return version.c_str();
}

MG_API void mg_set_folder_download_name_filter(mg_name_filter filter)
{
    nameFilter = filter;
    mega::setFolderDownloadNameFilter(filter ? filteredName : nullptr);
}

MG_API const char* mg_thumbnail_extensions(void) { return GfxProcessor::imageFormats(); }

// MARK: Engine

MG_API mg_engine* mg_engine_create(const char* userAgent, const char* basePath, int32_t workerThreads,
                                   int32_t makeThumbnails, mg_event_callback callback, void* context)
{
    megaglass::prepareVault();
    auto engine = std::make_unique<mg_engine>();
    engine->callback = callback;
    engine->context = context;
    std::unique_ptr<MegaGfxProvider> provider;
    if (makeThumbnails)
    {
        // The engine keeps a raw pointer to the processor for its whole life: the engine
        // object owns it and deletes it after the SDK instance.
        engine->gfx = std::make_unique<GfxProcessor>();
        provider.reset(MegaGfxProvider::createExternalInstance(engine->gfx.get()));
    }
    unsigned threads = static_cast<unsigned>(std::clamp(workerThreads, 1, 8));
    engine->api = std::make_unique<MegaApi>("", provider.get(), basePath, userAgent, threads, MegaApi::CLIENT_TYPE_DEFAULT);
    // The engine keeps the parts of streamed media on disk, and by default it never removes
    // them. With a threshold, it removes the files that were not read for 3 days (its default
    // age). The first check comes a minute after login, not 30 minutes: also in a short session.
    std::unique_ptr<MegaFileServiceReclaimOptions> reclaim(engine->api->fileServiceGetReclaimOptions());
    if (reclaim)
    {
        reclaim->setReclaimThreshold(0);
        reclaim->setReclaimTarget(0);
        reclaim->setDelay(60);
        engine->api->fileServiceSetReclaimOptions(reclaim.get());
    }
    engine->listener = std::make_unique<EngineListener>(engine.get());
    engine->api->addListener(engine->listener.get());
    return engine.release();
}

MG_API void mg_engine_detach(mg_engine* engine)
{
    if (!engine) return;
    std::lock_guard<std::mutex> guard(engine->callbackLock);
    engine->callback = nullptr;
    engine->context = nullptr;
}

MG_API void mg_engine_destroy(mg_engine* engine)
{
    if (!engine) return;
    mg_engine_detach(engine);
    if (engine->api && engine->listener) engine->api->removeListener(engine->listener.get());
    engine->api.reset();
    engine->listener.reset();
    engine->gfx.reset();
    delete engine;
}

// MARK: Requests

MG_API int32_t mg_request_type(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getType() : -1; }
MG_API const char* mg_request_link(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getLink() : nullptr; }
MG_API const char* mg_request_text(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getText() : nullptr; }
MG_API const char* mg_request_name(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getName() : nullptr; }
MG_API const char* mg_request_email(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getEmail() : nullptr; }
MG_API const char* mg_request_password(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getPassword() : nullptr; }
MG_API const char* mg_request_session_key(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getSessionKey() : nullptr; }
MG_API int64_t mg_request_number(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getNumber() : 0; }
MG_API int32_t mg_request_flag(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getFlag() : 0; }
MG_API int32_t mg_request_param_type(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getParamType() : 0; }
MG_API uint64_t mg_request_node_handle(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getNodeHandle() : MG_INVALID_HANDLE; }
MG_API uint64_t mg_request_parent_handle(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getParentHandle() : MG_INVALID_HANDLE; }
MG_API int64_t mg_request_total_bytes(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getTotalBytes() : 0; }
MG_API int64_t mg_request_transferred_bytes(const mg_request* r) { return r ? reinterpret_cast<const MegaRequest*>(r)->getTransferredBytes() : 0; }

MG_API mg_node* mg_request_public_node(const mg_request* r)
{
    if (!r) return nullptr;
    MegaNode* node = reinterpret_cast<const MegaRequest*>(r)->getPublicMegaNode();
    if (!node) return nullptr;
    auto* result = new mg_node();
    result->node.reset(node);
    return result;
}

MG_API int32_t mg_request_handles(const mg_request* r, uint64_t* handles, int32_t capacity)
{
    if (!r) return 0;
    MegaHandleList* list = reinterpret_cast<const MegaRequest*>(r)->getMegaHandleList();
    if (!list) return 0;
    int32_t count = static_cast<int32_t>(list->size());
    for (int32_t i = 0; i < count && i < capacity; i++) handles[i] = list->get(static_cast<unsigned>(i));
    return count;
}

MG_API int32_t mg_request_folder_info(const mg_request* r, mg_folder_info* info)
{
    if (!r || !info) return 0;
    MegaFolderInfo* folder = reinterpret_cast<const MegaRequest*>(r)->getMegaFolderInfo();
    if (!folder) return 0;
    info->current_size = folder->getCurrentSize();
    info->versions_size = folder->getVersionsSize();
    info->files = folder->getNumFiles();
    info->folders = folder->getNumFolders();
    info->versions = folder->getNumVersions();
    return 1;
}

MG_API int32_t mg_request_account_details(const mg_request* r, mg_engine* engine, mg_account_details* out)
{
    if (!r || !out) return 0;
    std::unique_ptr<MegaAccountDetails> details(reinterpret_cast<const MegaRequest*>(r)->getMegaAccountDetails());
    if (!details) return 0;
    out->pro_level = details->getProLevel();
    out->storage_used = details->getStorageUsed();
    out->storage_max = details->getStorageMax();
    out->transfer_used = details->getTransferUsed();
    out->transfer_max = details->getTransferMax();
    out->versions_used = details->getVersionStorageUsed();
    out->pro_expiration = details->getProExpiration();
    out->cloud_used = out->rubbish_used = out->backups_used = 0;
    if (engine && engine->api)
    {
        std::unique_ptr<MegaNode> root(engine->api->getRootNode());
        std::unique_ptr<MegaNode> rubbish(engine->api->getRubbishNode());
        std::unique_ptr<MegaNode> vault(engine->api->getVaultNode());
        if (root) out->cloud_used = details->getStorageUsed(root->getHandle());
        if (rubbish) out->rubbish_used = details->getStorageUsed(rubbish->getHandle());
        if (vault) out->backups_used = details->getStorageUsed(vault->getHandle());
    }
    return 1;
}

MG_API mg_list* mg_request_recent_nodes(const mg_request* r)
{
    auto* list = new mg_list();
    if (r)
    {
        if (MegaRecentActionBucketList* buckets = reinterpret_cast<const MegaRequest*>(r)->getRecentActions())
        {
            std::set<MegaHandle> seen;
            for (int b = 0; b < buckets->size(); b++)
            {
                MegaRecentActionBucket* bucket = buckets->get(b);
                const MegaNodeList* nodes = bucket ? bucket->getNodes() : nullptr;
                if (!nodes) continue;
                for (int i = 0; i < nodes->size(); i++)
                {
                    MegaNode* node = nodes->get(i);
                    if (node && seen.insert(node->getHandle()).second) list->add(nullptr, node, false);
                }
            }
        }
    }
    list->seal();
    return list;
}

// MARK: Nodes

MG_API mg_node* mg_node_get(mg_engine* engine, uint64_t handle)
{
    MegaNode* node = nodeOf(engine, handle);
    if (!node) return nullptr;
    auto* result = new mg_node();
    result->node.reset(node);
    return result;
}

MG_API mg_node* mg_node_authorize(mg_engine* engine, uint64_t handle)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return nullptr;
    MegaNode* authorized = engine->api->authorizeNode(node.get());
    if (!authorized) return nullptr;
    auto* result = new mg_node();
    result->node.reset(authorized);
    return result;
}

MG_API void mg_node_free(mg_node* node) { delete node; }

MG_API void mg_node_snapshot(const mg_node* node, mg_node_info* info)
{
    if (!node || !info) return;
    snapshot(nullptr, node->node.get(), *info, false);
}

MG_API uint64_t mg_root_handle(mg_engine* engine, int32_t type)
{
    if (!engine || !engine->api) return MG_INVALID_HANDLE;
    std::unique_ptr<MegaNode> node;
    switch (type)
    {
    case MG_TYPE_ROOT: node.reset(engine->api->getRootNode()); break;
    case MG_TYPE_VAULT: node.reset(engine->api->getVaultNode()); break;
    case MG_TYPE_RUBBISH: node.reset(engine->api->getRubbishNode()); break;
    default: break;
    }
    return node ? node->getHandle() : MG_INVALID_HANDLE;
}

MG_API int32_t mg_is_in_rubbish(mg_engine* engine, uint64_t handle)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    return node && (node->getType() == MegaNode::TYPE_RUBBISH || engine->api->isInRubbish(node.get()));
}

MG_API int64_t mg_link_expiry(mg_engine* engine, uint64_t handle)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    return node ? node->getExpirationTime() : -1;
}

MG_API int32_t mg_access_level(mg_engine* engine, uint64_t handle)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    return node ? engine->api->getAccess(node.get()) : -1;
}

MG_API int64_t mg_tree_size(mg_engine* engine, uint64_t handle)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    return node ? engine->api->getSize(node.get()) : 0;
}

MG_API int32_t mg_version_count(mg_engine* engine, uint64_t handle)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    return node && node->isFile() ? engine->api->getNumVersions(node.get()) : 0;
}

MG_API char* mg_node_path(mg_engine* engine, uint64_t handle)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    return node ? adopt(engine->api->getNodePath(node.get())) : nullptr;
}

MG_API mg_list* mg_children(mg_engine* engine, uint64_t parent, int32_t order, int32_t folderSizes)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, parent));
    if (!node) return nullptr;
    return listOf(engine->api.get(), engine->api->getChildren(node.get(), order), folderSizes != 0);
}

MG_API mg_list* mg_search(mg_engine* engine, const char* term, uint64_t parent, int32_t order, mg_cancel_token* token,
                          int32_t folderSizes)
{
    if (!engine || !engine->api) return nullptr;
    std::unique_ptr<MegaSearchFilter> filter(MegaSearchFilter::createInstance());
    filter->byName(term ? term : "");
    if (parent != MG_INVALID_HANDLE) filter->byLocationHandle(parent);
    else filter->byLocation(MegaApi::SEARCH_TARGET_ALL);
    MegaNodeList* result = engine->api->search(filter.get(), order, token ? token->token.get() : nullptr);
    // The search of all locations also finds the Rubbish Bin: its items are left out, because
    // the results show the actions of live items (links, shares).
    return listOf(engine->api.get(), result, folderSizes != 0, parent == MG_INVALID_HANDLE);
}

MG_API mg_list* mg_in_shares(mg_engine* engine, int32_t folderSizes)
{
    if (!engine || !engine->api) return nullptr;
    return listOf(engine->api.get(), engine->api->getInShares(), folderSizes != 0);
}

MG_API mg_list* mg_out_shares(mg_engine* engine, int32_t order, int32_t folderSizes)
{
    if (!engine || !engine->api) return nullptr;
    std::unique_ptr<MegaShareList> shares(engine->api->getOutShares(order));
    auto* list = new mg_list();
    std::set<MegaHandle> seen;
    for (int i = 0; shares && i < shares->size(); i++)
    {
        MegaShare* share = shares->get(i);
        if (!share || !seen.insert(share->getNodeHandle()).second) continue;
        std::unique_ptr<MegaNode> node(engine->api->getNodeByHandle(share->getNodeHandle()));
        if (node) list->add(engine->api.get(), node.get(), folderSizes != 0);
    }
    list->seal();
    return list;
}

MG_API mg_list* mg_public_links(mg_engine* engine, int32_t order, int32_t folderSizes)
{
    if (!engine || !engine->api) return nullptr;
    return listOf(engine->api.get(), engine->api->getPublicLinks(order), folderSizes != 0);
}

MG_API mg_list* mg_versions(mg_engine* engine, uint64_t handle)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return nullptr;
    return listOf(engine->api.get(), engine->api->getVersions(node.get()), false);
}

MG_API mg_list* mg_nodes_for_handles(mg_engine* engine, const uint64_t* handles, int32_t count, int32_t folderSizes)
{
    if (!engine || !engine->api) return nullptr;
    auto* list = new mg_list();
    for (int32_t i = 0; i < count; i++)
    {
        std::unique_ptr<MegaNode> node(nodeOf(engine, handles[i]));
        if (node) list->add(engine->api.get(), node.get(), folderSizes != 0);
    }
    list->seal();
    return list;
}

MG_API mg_list* mg_ancestors(mg_engine* engine, uint64_t handle)
{
    if (!engine || !engine->api) return nullptr;
    auto* list = new mg_list();
    std::unique_ptr<MegaNode> current(nodeOf(engine, handle));
    std::set<MegaHandle> visited;
    while (current && visited.insert(current->getHandle()).second)
    {
        list->add(nullptr, current.get(), false);
        if (current->isInShare()) break;
        current.reset(engine->api->getParentNode(current.get()));
    }
    list->seal();
    return list;
}

MG_API int32_t mg_list_count(const mg_list* list) { return list ? static_cast<int32_t>(list->items.size()) : 0; }
MG_API const mg_node_info* mg_list_items(const mg_list* list) { return list && !list->items.empty() ? list->items.data() : nullptr; }
MG_API void mg_list_free(mg_list* list) { delete list; }

struct mg_shares {
    std::unique_ptr<MegaShareList> list;
};

MG_API mg_shares* mg_node_shares(mg_engine* engine, uint64_t handle)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    auto* shares = new mg_shares();
    if (node) shares->list.reset(engine->api->getOutShares(node.get()));
    return shares;
}

MG_API int32_t mg_shares_count(const mg_shares* shares) { return shares && shares->list ? shares->list->size() : 0; }

MG_API void mg_share_at(const mg_shares* shares, int32_t index, mg_share_info* info)
{
    if (!shares || !shares->list || !info) return;
    MegaShare* share = shares->list->get(index);
    info->email = share ? share->getUser() : nullptr;
    info->access = share ? share->getAccess() : -1;
    info->pending = share ? share->isPending() : 0;
}

MG_API void mg_shares_free(mg_shares* shares) { delete shares; }

MG_API mg_cancel_token* mg_cancel_token_create(void)
{
    auto* token = new mg_cancel_token();
    token->token.reset(MegaCancelToken::createInstance());
    return token;
}

MG_API void mg_cancel_token_cancel(mg_cancel_token* token)
{
    if (token && token->token) token->token->cancel();
}

MG_API void mg_cancel_token_free(mg_cancel_token* token) { delete token; }

// MARK: Session

MG_API int32_t mg_login(mg_engine* engine, const char* email, const char* password, const char* pin,
                        mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    if (pin && *pin) engine->api->multiFactorAuthLogin(email, password, pin, listener(callback, context));
    else engine->api->login(email, password, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_fast_login(mg_engine* engine, const char* session, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->fastLogin(session, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_login_to_folder(mg_engine* engine, const char* link, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->loginToFolder(link, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_fetch_nodes(mg_engine* engine, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->fetchNodes(listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_logout(mg_engine* engine, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->logout(false, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_local_logout(mg_engine* engine, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->localLogout(listener(callback, context));
    return MG_OK;
}

MG_API char* mg_dump_session(mg_engine* engine)
{
    return engine && engine->api ? adopt(engine->api->dumpSession()) : nullptr;
}

MG_API char* mg_my_email(mg_engine* engine)
{
    return engine && engine->api ? adopt(engine->api->getMyEmail()) : nullptr;
}

MG_API int32_t mg_is_logged_in(mg_engine* engine) { return engine && engine->api ? engine->api->isLoggedIn() : 0; }

#define MG_SIMPLE_REQUEST(name, call)                                                        \
    MG_API int32_t name(mg_engine* engine, mg_request_callback callback, void* context)       \
    {                                                                                       \
        if (!engine || !engine->api) return MG_EINTERNAL;                                   \
        engine->api->call(listener(callback, context));                                     \
        return MG_OK;                                                                       \
    }

MG_SIMPLE_REQUEST(mg_get_account_details, getAccountDetails)
MG_SIMPLE_REQUEST(mg_mfa_get_code, multiFactorAuthGetCode)
MG_SIMPLE_REQUEST(mg_get_file_versions_option, getFileVersionsOption)
MG_SIMPLE_REQUEST(mg_clean_rubbish_bin, cleanRubbishBin)
MG_SIMPLE_REQUEST(mg_remove_versions, removeVersions)

MG_API int32_t mg_get_user_attribute(mg_engine* engine, int32_t type, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->getUserAttribute(type, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_mfa_check(mg_engine* engine, const char* email, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->multiFactorAuthCheck(email, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_mfa_enable(mg_engine* engine, const char* pin, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->multiFactorAuthEnable(pin, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_mfa_disable(mg_engine* engine, const char* pin, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->multiFactorAuthDisable(pin, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_change_password(mg_engine* engine, const char* current, const char* next, const char* pin,
                                  mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    if (pin && *pin) engine->api->multiFactorAuthChangePassword(current, next, pin, listener(callback, context));
    else engine->api->changePassword(current, next, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_set_file_versions_option(mg_engine* engine, int32_t disable, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->setFileVersionsOption(disable != 0, listener(callback, context));
    return MG_OK;
}

// MARK: Node operations

MG_API int32_t mg_create_folder(mg_engine* engine, const char* name, uint64_t parent, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, parent));
    if (!node) return MG_ENOENT;
    engine->api->createFolder(name, node.get(), listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_rename(mg_engine* engine, uint64_t handle, const char* name, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    engine->api->renameNode(node.get(), name, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_move(mg_engine* engine, uint64_t handle, uint64_t parent, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    std::unique_ptr<MegaNode> target(nodeOf(engine, parent));
    if (!node || !target) return MG_ENOENT;
    engine->api->moveNode(node.get(), target.get(), listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_copy(mg_engine* engine, const mg_node* node, uint64_t parent, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> target(nodeOf(engine, parent));
    if (!node || !node->node || !target) return MG_ENOENT;
    engine->api->copyNode(node->node.get(), target.get(), listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_remove(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    engine->api->remove(node.get(), listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_remove_version(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    engine->api->removeVersion(node.get(), listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_export(mg_engine* engine, uint64_t handle, int64_t expires, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    engine->api->exportNode(node.get(), expires > 0 ? expires : 0, false, false, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_disable_export(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    engine->api->disableExport(node.get(), listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_encrypt_link(mg_engine* engine, const char* link, const char* password, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->encryptLinkWithPassword(link, password, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_decrypt_link(mg_engine* engine, const char* link, const char* password, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->decryptPasswordProtectedLink(link, password, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_share(mg_engine* engine, uint64_t handle, const char* email, int32_t access, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    engine->api->share(node.get(), email, access, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_open_share_dialog(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    engine->api->openShareDialog(node.get(), listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_set_label(mg_engine* engine, uint64_t handle, int32_t label, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    if (label <= 0) engine->api->resetNodeLabel(node.get(), listener(callback, context));
    else engine->api->setNodeLabel(node.get(), label, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_set_favourite(mg_engine* engine, uint64_t handle, int32_t favourite, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    engine->api->setNodeFavourite(node.get(), favourite != 0, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_favourites(mg_engine* engine, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->getFavourites(nullptr, 0, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_recent_actions(mg_engine* engine, int32_t days, int32_t maxNodes, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->getRecentActionsAsync(static_cast<unsigned>(days), static_cast<unsigned>(maxNodes), false,
                                       listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_get_folder_info(mg_engine* engine, uint64_t handle, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, handle));
    if (!node) return MG_ENOENT;
    engine->api->getFolderInfo(node.get(), listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_restore_version(mg_engine* engine, uint64_t version, mg_request_callback callback, void* context)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, version));
    if (!node) return MG_ENOENT;
    engine->api->restoreVersion(node.get(), listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_public_node(mg_engine* engine, const char* link, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->getPublicNode(link, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_folder_link_info(mg_engine* engine, const char* link, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->getPublicLinkInformation(link, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_get_attribute(mg_engine* engine, const mg_node* node, int32_t preview, const char* path,
                                mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    if (!node || !node->node) return MG_ENOENT;
    if (preview) engine->api->getPreview(node->node.get(), path, listener(callback, context));
    else engine->api->getThumbnail(node->node.get(), path, listener(callback, context));
    return MG_OK;
}

MG_API void mg_cancel_attribute(mg_engine* engine, const mg_node* node, int32_t preview)
{
    if (!engine || !engine->api || !node || !node->node) return;
    if (preview) engine->api->cancelGetPreview(node->node.get());
    else engine->api->cancelGetThumbnail(node->node.get());
}

// MARK: Contacts

struct mg_contacts {
    std::unique_ptr<MegaUserList> users;
    std::unique_ptr<MegaContactRequestList> incoming;
    std::unique_ptr<MegaContactRequestList> outgoing;
};

MG_API mg_contacts* mg_contacts_read(mg_engine* engine)
{
    auto* contacts = new mg_contacts();
    if (engine && engine->api)
    {
        contacts->users.reset(engine->api->getContacts());
        contacts->incoming.reset(engine->api->getIncomingContactRequests());
        contacts->outgoing.reset(engine->api->getOutgoingContactRequests());
    }
    return contacts;
}

MG_API int32_t mg_contacts_count(const mg_contacts* c) { return c && c->users ? c->users->size() : 0; }

MG_API void mg_contact_at(const mg_contacts* c, int32_t index, mg_contact_info* info)
{
    if (!c || !c->users || !info) return;
    MegaUser* user = c->users->get(index);
    info->handle = user ? user->getHandle() : MG_INVALID_HANDLE;
    info->email = user ? user->getEmail() : nullptr;
    info->visibility = user ? user->getVisibility() : 0;
}

MG_API int32_t mg_contact_requests_count(const mg_contacts* c)
{
    if (!c) return 0;
    return (c->incoming ? c->incoming->size() : 0) + (c->outgoing ? c->outgoing->size() : 0);
}

MG_API void mg_contact_request_at(const mg_contacts* c, int32_t index, mg_contact_request_info* info)
{
    if (!c || !info) return;
    int incoming = c->incoming ? c->incoming->size() : 0;
    bool outgoing = index >= incoming;
    MegaContactRequest* request = outgoing ? (c->outgoing ? c->outgoing->get(index - incoming) : nullptr)
                                           : c->incoming->get(index);
    *info = mg_contact_request_info{};
    info->outgoing = outgoing;
    if (!request) return;
    info->handle = request->getHandle();
    info->source_email = request->getSourceEmail();
    info->target_email = request->getTargetEmail();
    info->message = request->getSourceMessage();
    info->created = request->getCreationTime();
}

MG_API void mg_contacts_free(mg_contacts* c) { delete c; }

MG_API int32_t mg_invite_contact(mg_engine* engine, const char* email, int32_t action, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->inviteContact(email, nullptr, action, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_reply_contact_request(mg_engine* engine, uint64_t handle, int32_t action, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    std::unique_ptr<MegaContactRequestList> list(engine->api->getIncomingContactRequests());
    for (int i = 0; list && i < list->size(); i++)
    {
        MegaContactRequest* request = list->get(i);
        if (request && request->getHandle() == handle)
        {
            engine->api->replyContactRequest(request, action, listener(callback, context));
            return MG_OK;
        }
    }
    return MG_ENOENT;
}

MG_API int32_t mg_remove_contact(mg_engine* engine, const char* email, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    std::unique_ptr<MegaUser> user(engine->api->getContact(email));
    if (!user) return MG_ENOENT;
    engine->api->removeContact(user.get(), listener(callback, context));
    return MG_OK;
}

// MARK: Transfers

namespace {

/// The listener of one download: its updates and its finish, then it deletes itself.
class TransferListener final : public MegaTransferListener {
public:
    TransferListener(mg_transfer_callback callback, void* context) : mCallback(callback), mContext(context) {}

    void onTransferUpdate(MegaApi*, MegaTransfer* transfer) override
    {
        mg_transfer_info info{};
        describe(transfer, nullptr, false, info);
        mCallback(mContext, &info, 0);
    }

    void onTransferFinish(MegaApi*, MegaTransfer* transfer, MegaError* error) override
    {
        mg_transfer_info info{};
        describe(transfer, error, true, info);
        mCallback(mContext, &info, 1);
        delete this;
    }

private:
    mg_transfer_callback mCallback;
    void* mContext;
};

} // namespace

MG_API int32_t mg_start_download(mg_engine* engine, const mg_node* node, const char* localFolder, const char* fileName,
                                 const char* appData, int32_t startFirst, mg_cancel_token* token, int32_t collisionCheck,
                                 int32_t collisionResolution, mg_transfer_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    if (!node || !node->node) return MG_ENOENT;
    MegaTransferListener* transferListener = callback ? new TransferListener(callback, context) : nullptr;
    engine->api->startDownload(node->node.get(), localFolder, fileName, appData, startFirst != 0,
                               token ? token->token.get() : nullptr, collisionCheck, collisionResolution, false,
                               transferListener);
    return MG_OK;
}

MG_API int32_t mg_start_upload(mg_engine* engine, const char* localPath, uint64_t parent)
{
    std::unique_ptr<MegaNode> node(nodeOf(engine, parent));
    if (!node) return MG_ENOENT;
    MegaUploadOptions options;
    engine->api->startUpload(std::string(localPath ? localPath : ""), node.get(), nullptr, &options, nullptr);
    return MG_OK;
}

MG_API int32_t mg_list_transfers(mg_engine* engine, mg_transfer_callback callback, void* context)
{
    if (!engine || !engine->api || !callback) return 0;
    std::unique_ptr<MegaTransferList> list(engine->api->getTransfers());
    int count = list ? list->size() : 0;
    for (int i = 0; i < count; i++)
    {
        MegaTransfer* transfer = list->get(i);
        if (!transfer) continue;
        mg_transfer_info info{};
        describe(transfer, nullptr, false, info);
        callback(context, &info, 0);
    }
    return count;
}

MG_API void mg_cancel_transfer(mg_engine* engine, int32_t tag)
{
    if (engine && engine->api) engine->api->cancelTransferByTag(tag);
}

MG_API void mg_pause_transfer(mg_engine* engine, int32_t tag, int32_t pause)
{
    if (engine && engine->api) engine->api->pauseTransferByTag(tag, pause != 0);
}

MG_API void mg_move_transfer_to_first(mg_engine* engine, int32_t tag)
{
    if (!engine || !engine->api) return;
    std::unique_ptr<MegaTransfer> transfer(engine->api->getTransferByTag(tag));
    if (transfer) engine->api->moveTransferToFirst(transfer.get());
}

MG_API int32_t mg_retry_transfer(mg_engine* engine, int32_t tag)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    std::unique_ptr<MegaTransfer> transfer;
    {
        std::lock_guard<std::mutex> guard(engine->failedLock);
        auto found = engine->failed.find(tag);
        if (found == engine->failed.end()) return MG_ENOENT;
        transfer = std::move(found->second);
        engine->failed.erase(found);
        engine->failedOrder.erase(std::remove(engine->failedOrder.begin(), engine->failedOrder.end(), tag),
                                  engine->failedOrder.end());
    }
    // The new transfer arrives through the engine events, with a new tag.
    engine->api->retryTransfer(transfer.get());
    return MG_OK;
}

MG_API void mg_forget_failed_transfer(mg_engine* engine, int32_t tag)
{
    if (!engine) return;
    std::lock_guard<std::mutex> guard(engine->failedLock);
    engine->failed.erase(tag);
    engine->failedOrder.erase(std::remove(engine->failedOrder.begin(), engine->failedOrder.end(), tag),
                              engine->failedOrder.end());
}

MG_API int32_t mg_pause_all(mg_engine* engine, int32_t pause, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->pauseTransfers(pause != 0, listener(callback, context));
    return MG_OK;
}

MG_API void mg_set_limits(mg_engine* engine, int32_t downloads, int32_t uploads, int64_t downloadLimit, int64_t uploadLimit)
{
    if (!engine || !engine->api) return;
    engine->api->setMaxConnections(MegaTransfer::TYPE_DOWNLOAD, std::clamp(downloads, 1, 32));
    engine->api->setMaxConnections(MegaTransfer::TYPE_UPLOAD, std::clamp(uploads, 1, 32));
    engine->api->setMaxDownloadSpeed(std::max<int64_t>(0, downloadLimit));
    engine->api->setMaxUploadSpeed(std::max<int64_t>(0, uploadLimit));
}

MG_API int64_t mg_current_speed(mg_engine* engine, int32_t upload)
{
    if (!engine || !engine->api) return 0;
    return upload ? engine->api->getCurrentUploadSpeed() : engine->api->getCurrentDownloadSpeed();
}

MG_API int64_t mg_bandwidth_overquota_delay(mg_engine* engine)
{
    return engine && engine->api ? engine->api->getBandwidthOverquotaDelay() : 0;
}

// MARK: Streaming

MG_API int32_t mg_http_server_start(mg_engine* engine)
{
    if (!engine || !engine->api) return 0;
    std::lock_guard<std::mutex> guard(engine->serverLock);
    if (engine->api->httpServerIsRunning()) return 1;
    for (int port = 47810; port <= 47820; port++)
    {
        if (engine->api->httpServerStart(true, port))
        {
            engine->api->httpServerSetRestrictedMode(MegaApi::HTTP_SERVER_ALLOW_CREATED_LOCAL_LINKS);
            return 1;
        }
    }
    return 0;
}

MG_API void mg_http_server_stop(mg_engine* engine)
{
    if (!engine || !engine->api) return;
    std::lock_guard<std::mutex> guard(engine->serverLock);
    if (engine->api->httpServerIsRunning()) engine->api->httpServerStop();
}

MG_API int32_t mg_http_server_running(mg_engine* engine)
{
    return engine && engine->api && engine->api->httpServerIsRunning() ? 1 : 0;
}

MG_API char* mg_http_server_link(mg_engine* engine, const mg_node* node)
{
    if (!engine || !engine->api || !node || !node->node) return nullptr;
    std::lock_guard<std::mutex> guard(engine->serverLock);
    return adopt(engine->api->httpServerGetLocalLink(node->node.get()));
}

MG_API void mg_clear_stream_cache(mg_engine* engine)
{
    if (!engine || !engine->api) return;
    std::unique_ptr<MegaFileServiceReclaimOptions> all(MegaFileServiceReclaimOptions::create());
    if (!all) return;
    all->setAgeThreshold(0);
    all->setReclaimThreshold(0);
    all->setReclaimTarget(0);
    engine->api->fileServiceReclaim(all.get(), nullptr);
}

// MARK: Sync and backup

struct mg_syncs {
    std::unique_ptr<MegaSyncList> list;
    std::vector<std::unique_ptr<const char[]>> errors;
};

MG_API mg_syncs* mg_syncs_read(mg_engine* engine)
{
    auto* syncs = new mg_syncs();
    if (engine && engine->api) syncs->list.reset(engine->api->getSyncs());
    int count = syncs->list ? syncs->list->size() : 0;
    for (int i = 0; i < count; i++)
    {
        MegaSync* sync = syncs->list->get(i);
        syncs->errors.emplace_back(sync && sync->getError() ? MegaSync::getMegaSyncErrorCode(sync->getError()) : nullptr);
    }
    return syncs;
}

MG_API int32_t mg_syncs_count(const mg_syncs* syncs) { return syncs && syncs->list ? syncs->list->size() : 0; }

MG_API void mg_sync_at(const mg_syncs* syncs, int32_t index, mg_sync_info* info)
{
    if (!syncs || !syncs->list || !info) return;
    MegaSync* sync = syncs->list->get(index);
    *info = mg_sync_info{};
    if (!sync) return;
    info->backup_id = sync->getBackupId();
    info->remote_handle = sync->getMegaHandle();
    info->name = sync->getName();
    info->local_path = sync->getLocalFolder();
    info->remote_path = sync->getLastKnownMegaFolder();
    info->type = sync->getType();
    info->run_state = sync->getRunState();
    info->error = sync->getError();
    info->warning = sync->getWarning();
    info->error_text = syncs->errors[static_cast<size_t>(index)].get();
}

MG_API void mg_syncs_free(mg_syncs* syncs) { delete syncs; }

MG_API int32_t mg_is_syncing(mg_engine* engine) { return engine && engine->api && engine->api->isSyncing() ? 1 : 0; }
MG_API int32_t mg_is_sync_stalled(mg_engine* engine) { return engine && engine->api && engine->api->isSyncStalled() ? 1 : 0; }

MG_API int32_t mg_add_sync(mg_engine* engine, int32_t type, const char* localPath, const char* name, uint64_t remote,
                           mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    MegaApi* api = engine->api.get();
    std::string local(localPath ? localPath : "");
    std::string label(name ? name : "");
    bool backup = type == MegaSync::TYPE_BACKUP;

    auto start = [=]() {
        api->syncFolder(static_cast<MegaSync::SyncType>(type), local.c_str(), label.empty() ? nullptr : label.c_str(),
                        backup ? INVALID_HANDLE : remote, nullptr, listener(callback, context));
    };
    auto failWith = [=](MegaError* error) { fail(callback, context, error->getErrorCode(), error->getErrorString()); };

    // Backups go to Backups/<device name>/<folder>. The account needs the "My backups"
    // folder attribute first, as in the official clients.
    auto prepareBackups = [=]() {
        if (!backup)
        {
            start();
            return;
        }
        api->getUserAttribute(MegaApi::USER_ATTR_MY_BACKUPS_FOLDER, new FunctionListener([=](MegaRequest*, MegaError* error) {
            if (error->getErrorCode() == MegaError::API_OK) return start();
            if (error->getErrorCode() != MegaError::API_ENOENT) return failWith(error);
            api->setMyBackupsFolder("My backups", new FunctionListener([=](MegaRequest*, MegaError* setError) {
                if (setError->getErrorCode() == MegaError::API_OK) start();
                else failWith(setError);
            }));
        }));
    };

    // Syncs and backups need a device name.
    api->getDeviceName(nullptr, new FunctionListener([=](MegaRequest*, MegaError* error) {
        if (error->getErrorCode() == MegaError::API_OK) return prepareBackups();
        if (error->getErrorCode() != MegaError::API_ENOENT) return failWith(error);
        api->setDeviceName(nullptr, computerName().c_str(), new FunctionListener([=](MegaRequest*, MegaError* setError) {
            if (setError->getErrorCode() == MegaError::API_OK) prepareBackups();
            else failWith(setError);
        }));
    }));
    return MG_OK;
}

MG_API int32_t mg_remove_sync(mg_engine* engine, uint64_t backupId, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->removeSync(backupId, listener(callback, context));
    return MG_OK;
}

MG_API int32_t mg_set_sync_running(mg_engine* engine, uint64_t backupId, int32_t running, mg_request_callback callback, void* context)
{
    if (!engine || !engine->api) return MG_EINTERNAL;
    engine->api->setSyncRunState(backupId, running ? MegaSync::RUNSTATE_RUNNING : MegaSync::RUNSTATE_SUSPENDED,
                                 listener(callback, context));
    return MG_OK;
}

MG_API void mg_rescan_sync(mg_engine* engine, uint64_t backupId)
{
    if (engine && engine->api) engine->api->rescanSync(backupId, false);
}

MG_API char* mg_sync_error_text(int32_t error) { return adopt(const_cast<char*>(MegaSync::getMegaSyncErrorCode(error))); }

struct mg_stalls {
    struct Stall {
        int32_t reason = 0;
        int32_t cloudSide = 0;
        std::vector<int32_t> problems;
        std::vector<std::string> local;
        std::vector<std::string> cloud;
        std::vector<const char*> localPointers;
        std::vector<const char*> cloudPointers;
    };
    std::vector<Stall> stalls;
};

MG_API int32_t mg_fetch_stalls(mg_engine* engine, mg_stalls_callback callback, void* context)
{
    if (!engine || !engine->api || !callback) return MG_EINTERNAL;
    engine->api->getMegaSyncStallList(new FunctionListener([=](MegaRequest* request, MegaError* error) {
        // A failed read is not an empty list: the callback gets NULL.
        if (error && error->getErrorCode() != MegaError::API_OK)
        {
            callback(context, nullptr);
            return;
        }
        mg_stalls result;
        if (MegaSyncStallList* list = request->getMegaSyncStallList())
        {
            for (size_t i = 0; i < list->size(); i++)
            {
                const MegaSyncStall* stall = list->get(i);
                if (!stall) continue;
                mg_stalls::Stall value;
                value.reason = static_cast<int32_t>(stall->reason());
                value.cloudSide = stall->detectedCloudSide();
                // path() can be NULL; empty and repeated paths are not listed. pathProblem() is
                // -1 or NoProblem (0) when the path has no problem.
                for (int cloud = 0; cloud < 2; cloud++)
                {
                    auto& paths = cloud ? value.cloud : value.local;
                    for (unsigned p = 0; p < stall->pathCount(cloud != 0); p++)
                    {
                        const char* path = stall->path(cloud != 0, static_cast<int>(p));
                        if (path && *path && std::find(paths.begin(), paths.end(), path) == paths.end()) paths.emplace_back(path);
                        int problem = stall->pathProblem(cloud != 0, static_cast<int>(p));
                        if (problem > 0) value.problems.push_back(problem);
                    }
                }
                result.stalls.push_back(std::move(value));
            }
        }
        for (auto& stall : result.stalls)
        {
            for (auto& path : stall.local) stall.localPointers.push_back(path.c_str());
            for (auto& path : stall.cloud) stall.cloudPointers.push_back(path.c_str());
        }
        callback(context, &result);
    }));
    return MG_OK;
}

MG_API int32_t mg_stalls_count(const mg_stalls* stalls) { return stalls ? static_cast<int32_t>(stalls->stalls.size()) : 0; }

MG_API void mg_stall_at(const mg_stalls* stalls, int32_t index, mg_stall_info* info)
{
    if (!stalls || !info) return;
    const auto& stall = stalls->stalls[static_cast<size_t>(index)];
    info->reason = stall.reason;
    info->detected_cloud_side = stall.cloudSide;
    info->problem_count = static_cast<int32_t>(stall.problems.size());
    info->local_count = static_cast<int32_t>(stall.localPointers.size());
    info->cloud_count = static_cast<int32_t>(stall.cloudPointers.size());
    info->problems = stall.problems.data();
    info->local_paths = stall.localPointers.data();
    info->cloud_paths = stall.cloudPointers.data();
}

// MARK: Diagnostics

MG_API int32_t mg_create_thumbnail(mg_engine* engine, const char* imagePath, const char* dstPath, int32_t preview)
{
    if (!engine || !engine->api || !engine->gfx) return 0;
    return (preview ? engine->api->createPreview(imagePath, dstPath) : engine->api->createThumbnail(imagePath, dstPath)) ? 1 : 0;
}

MG_API int32_t mg_has_hardware_aes(void) { return CryptoPP::HasAESNI() ? 1 : 0; }

MG_API double mg_aes_ctr_throughput(int32_t megabytes)
{
    std::vector<CryptoPP::byte> key(16, 0x42), iv(16, 0x24), buffer(1 << 20, 0x5a);
    CryptoPP::CTR_Mode<CryptoPP::AES>::Encryption cipher(key.data(), key.size(), iv.data());
    auto start = std::chrono::steady_clock::now();
    for (int32_t i = 0; i < megabytes; i++) cipher.ProcessData(buffer.data(), buffer.data(), buffer.size());
    std::chrono::duration<double> elapsed = std::chrono::steady_clock::now() - start;
    return megabytes / elapsed.count();
}

MG_API double mg_cbc_mac_throughput(int32_t megabytes)
{
    std::vector<CryptoPP::byte> key(16, 0x42), buffer(1 << 20, 0x5a), digest(16);
    CryptoPP::CBC_MAC<CryptoPP::AES> mac(key.data(), key.size());
    auto start = std::chrono::steady_clock::now();
    for (int32_t i = 0; i < megabytes; i++) mac.Update(buffer.data(), buffer.size());
    mac.Final(digest.data());
    std::chrono::duration<double> elapsed = std::chrono::steady_clock::now() - start;
    return megabytes / elapsed.count();
}

} // extern "C"
