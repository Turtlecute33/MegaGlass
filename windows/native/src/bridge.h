// SPDX-License-Identifier: GPL-3.0-only
#pragma once

#include "megaglass.h"
#include "megaapi.h"

#include <atomic>
#include <cstring>
#include <deque>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

namespace megaglass {

/// Installs the database key hook of the app lock (vault.cpp). Each engine calls it before it
/// exists, so that no engine opens a database without the app lock decision.
void prepareVault();


/// Copies a string into the heap of this DLL; the caller frees it with mg_free.
char* duplicate(const char* value);
/// Takes a string that the SDK allocated with new[] and copies it into this DLL's heap.
char* adopt(char* sdkString);

class GfxProcessor;
class EngineListener;

} // namespace megaglass

/// The app data of preview downloads: the transfer list hides them.
constexpr const char* kPreviewAppData = "megaglass-preview";

struct mg_engine {
    std::unique_ptr<megaglass::GfxProcessor> gfx;
    std::unique_ptr<mega::MegaApi> api;
    std::unique_ptr<megaglass::EngineListener> listener;

    std::mutex callbackLock;
    mg_event_callback callback = nullptr;
    void* context = nullptr;

    /// Failed transfers of the list, kept for a retry. Bounded.
    std::mutex failedLock;
    std::map<int, std::unique_ptr<mega::MegaTransfer>> failed;
    std::deque<int> failedOrder;

    /// The local streaming server: start, link and stop run one at a time.
    std::mutex serverLock;

    void emit(const mg_event& event);
};

struct mg_node {
    std::unique_ptr<mega::MegaNode> node;
};

struct mg_cancel_token {
    std::unique_ptr<mega::MegaCancelToken> token;
};

struct mg_list {
    std::vector<mg_node_info> items;
    std::string names;
    std::vector<size_t> offsets;

    void add(mega::MegaApi* api, mega::MegaNode* node, bool folderSizes);
    /// Sets the name pointers into `names`. Call once, after the last add.
    void seal();
};

namespace megaglass {

void snapshot(mega::MegaApi* api, mega::MegaNode* node, mg_node_info& info, bool folderSize);
/// Fills `info` from a transfer; the strings point into the transfer and the error.
void describe(mega::MegaTransfer* transfer, mega::MegaError* error, bool finished, mg_transfer_info& info);
/// The transfers that the list shows: not the files inside a folder transfer, streams,
/// preview downloads, or the transfers of syncs and backups.
bool isListed(mega::MegaTransfer* transfer);

/// One-shot request listener that forwards the progress and the result, then deletes itself.
class RequestListener final : public mega::MegaRequestListener {
public:
    RequestListener(mg_request_callback callback, void* context) : mCallback(callback), mContext(context) {}

    void onRequestUpdate(mega::MegaApi*, mega::MegaRequest* request) override;
    void onRequestFinish(mega::MegaApi*, mega::MegaRequest* request, mega::MegaError* error) override;

private:
    mg_request_callback mCallback;
    void* mContext;
};

/// A request listener that runs a C++ function at finish, then deletes itself.
class FunctionListener final : public mega::MegaRequestListener {
public:
    using Function = std::function<void(mega::MegaRequest*, mega::MegaError*)>;
    explicit FunctionListener(Function function) : mFunction(std::move(function)) {}
    void onRequestFinish(mega::MegaApi*, mega::MegaRequest* request, mega::MegaError* error) override
    {
        mFunction(request, error);
        delete this;
    }

private:
    Function mFunction;
};

/// The global, transfer and sync events of one engine.
class EngineListener final : public mega::MegaListener {
public:
    explicit EngineListener(mg_engine* engine) : mEngine(engine) {}

    void onRequestFinish(mega::MegaApi*, mega::MegaRequest* request, mega::MegaError* error) override;
    void onTransferStart(mega::MegaApi*, mega::MegaTransfer* transfer) override;
    void onTransferUpdate(mega::MegaApi*, mega::MegaTransfer* transfer) override;
    void onTransferTemporaryError(mega::MegaApi*, mega::MegaTransfer* transfer, mega::MegaError* error) override;
    void onTransferFinish(mega::MegaApi*, mega::MegaTransfer* transfer, mega::MegaError* error) override;
    void onUsersUpdate(mega::MegaApi*, mega::MegaUserList*) override;
    void onNodesUpdate(mega::MegaApi*, mega::MegaNodeList* nodes) override;
    void onAccountUpdate(mega::MegaApi*) override;
    void onContactRequestsUpdate(mega::MegaApi*, mega::MegaContactRequestList*) override;
    void onEvent(mega::MegaApi*, mega::MegaEvent* event) override;
    void onSyncAdded(mega::MegaApi*, mega::MegaSync*) override;
    void onSyncDeleted(mega::MegaApi*, mega::MegaSync*) override;
    void onSyncStateChanged(mega::MegaApi*, mega::MegaSync*) override;
    void onSyncRemoteRootChanged(mega::MegaApi*, mega::MegaSync*) override;
    void onSyncStatsUpdated(mega::MegaApi*, mega::MegaSyncStats* stats) override;
    void onGlobalSyncStateChanged(mega::MegaApi*) override;

private:
    void simple(int kind);
    void transfer(int kind, mega::MegaTransfer* transfer, mega::MegaError* error);

    mg_engine* mEngine;
};

} // namespace megaglass
