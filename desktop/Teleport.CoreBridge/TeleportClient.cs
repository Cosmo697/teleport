using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Teleport.CoreBridge.Models;

namespace Teleport.CoreBridge;

/// <summary>
/// Managed wrapper around the Rust P2P engine (`teleport_core.dll`).
/// Keeps the event callback delegate pinned for the lifetime of the client.
/// </summary>
public sealed class TeleportClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private IntPtr _handle;
    private readonly NativeMethods.EventCallbackDelegate _callbackDelegate;
    private readonly GCHandle _callbackPin;
    private bool _disposed;

    public event Action<string, JsonElement>? EventReceived;
    public event Action<TransferProgress>? TransferUpdated;
    public event Action<string, FsDelta>? RemoteFsDeltaReceived;
    public event Action<FsDelta>? LocalFsDeltaReceived;
    public event Action<PendingPairRequest>? PairRequestReceived;
    public event Action<NearbyPeer>? NearbyPeerDiscovered;
    public event Action<string>? NearbyPeerLost;
    public event Action<string, PathTelemetry>? PeerConnected;
    public event Action<string>? PeerDisconnected;
    public event Action<PeerRecord>? PeerUpdated;
    public event Action<string>? PeerRemoved;
    public event Action<string, bool>? RemoteStealthChanged;
    public event Action<BeamedTextMessage>? TextBeamed;
    public event Action<IncomingTransferPromptEvent>? IncomingTransferPrompt;
    public event Action<string>? EngineError;

    public static string GetCoreVersion()
    {
        IntPtr ptr = NativeMethods.teleport_core_version();
        return NativeMethods.TakeString(ptr);
    }

    public TeleportClient(EngineConfig config)
    {
        _callbackDelegate = OnNativeEvent;
        _callbackPin = GCHandle.Alloc(_callbackDelegate);

        string cfgJson = JsonSerializer.Serialize(config, JsonOpts);
        _handle = NativeMethods.teleport_engine_start(cfgJson, _callbackDelegate, IntPtr.Zero, out IntPtr errPtr);
        if (_handle == IntPtr.Zero)
        {
            _callbackPin.Free();
            string err = NativeMethods.TakeString(errPtr);
            throw new InvalidOperationException($"Failed to start Teleport engine: {err}");
        }
    }

    private void OnNativeEvent(IntPtr jsonPtr, IntPtr _userData)
    {
        if (jsonPtr == IntPtr.Zero) return;
        try
        {
            string? json = Marshal.PtrToStringUTF8(jsonPtr);
            if (string.IsNullOrEmpty(json)) return;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement.Clone();
            if (!root.TryGetProperty("type", out var typeProp)) return;
            string evType = typeProp.GetString() ?? string.Empty;

            EventReceived?.Invoke(evType, root);

            switch (evType)
            {
                case "transfer_updated":
                    if (root.TryGetProperty("progress", out var prog))
                    {
                        var p = prog.Deserialize<TransferProgress>(JsonOpts);
                        if (p is not null) TransferUpdated?.Invoke(p);
                    }
                    break;
                case "remote_fs_delta":
                    if (root.TryGetProperty("endpoint_id", out var eid) && root.TryGetProperty("delta", out var d))
                    {
                        var delta = d.Deserialize<FsDelta>(JsonOpts);
                        if (delta is not null) RemoteFsDeltaReceived?.Invoke(eid.GetString() ?? "", delta);
                    }
                    break;
                case "local_fs_delta":
                    if (root.TryGetProperty("delta", out var ld))
                    {
                        var delta = ld.Deserialize<FsDelta>(JsonOpts);
                        if (delta is not null) LocalFsDeltaReceived?.Invoke(delta);
                    }
                    break;
                case "pair_request_received":
                    if (root.TryGetProperty("request", out var req))
                    {
                        var r = req.Deserialize<PendingPairRequest>(JsonOpts);
                        if (r is not null) PairRequestReceived?.Invoke(r);
                    }
                    break;
                case "nearby_peer_discovered":
                    if (root.TryGetProperty("peer", out var np))
                    {
                        var p = np.Deserialize<NearbyPeer>(JsonOpts);
                        if (p is not null) NearbyPeerDiscovered?.Invoke(p);
                    }
                    break;
                case "nearby_peer_lost":
                    if (root.TryGetProperty("endpoint_id", out var lostId))
                    {
                        NearbyPeerLost?.Invoke(lostId.GetString() ?? "");
                    }
                    break;
                case "peer_connected":
                    if (root.TryGetProperty("endpoint_id", out var cid) && root.TryGetProperty("telemetry", out var tel))
                    {
                        var t = tel.Deserialize<PathTelemetry>(JsonOpts);
                        if (t is not null) PeerConnected?.Invoke(cid.GetString() ?? "", t);
                    }
                    break;
                case "peer_disconnected":
                    if (root.TryGetProperty("endpoint_id", out var did))
                    {
                        PeerDisconnected?.Invoke(did.GetString() ?? "");
                    }
                    break;
                case "peer_updated":
                    if (root.TryGetProperty("peer", out var pr))
                    {
                        var peer = pr.Deserialize<PeerRecord>(JsonOpts);
                        if (peer is not null) PeerUpdated?.Invoke(peer);
                    }
                    break;
                case "peer_removed":
                    if (root.TryGetProperty("endpoint_id", out var rid))
                    {
                        PeerRemoved?.Invoke(rid.GetString() ?? "");
                    }
                    break;
                case "remote_stealth_changed":
                    if (root.TryGetProperty("endpoint_id", out var seid) && root.TryGetProperty("enabled", out var sen))
                    {
                        RemoteStealthChanged?.Invoke(seid.GetString() ?? "", sen.GetBoolean());
                    }
                    break;
                case "text_beamed":
                    {
                        var beam = root.Deserialize<BeamedTextMessage>(JsonOpts);
                        if (beam is not null) TextBeamed?.Invoke(beam);
                    }
                    break;
                case "incoming_transfer_prompt":
                    {
                        var prompt = root.Deserialize<IncomingTransferPromptEvent>(JsonOpts);
                        if (prompt is not null) IncomingTransferPrompt?.Invoke(prompt);
                    }
                    break;
                case "error":
                    if (root.TryGetProperty("message", out var msg))
                    {
                        EngineError?.Invoke(msg.GetString() ?? "Unknown engine error");
                    }
                    break;
            }
        }
        catch
        {
            // Never let exceptions escape back into Rust FFI callbacks.
        }
    }

    public Task<T> SendCommandAsync<T>(object command)
    {
        return Task.Run(() =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            string cmdJson = JsonSerializer.Serialize(command, JsonOpts);
            IntPtr resPtr = NativeMethods.teleport_engine_command(_handle, cmdJson, out IntPtr errPtr);
            if (resPtr == IntPtr.Zero)
            {
                string err = NativeMethods.TakeString(errPtr);
                throw new InvalidOperationException($"Engine command failed: {err}");
            }
            string respJson = NativeMethods.TakeString(resPtr);
            var parsed = JsonSerializer.Deserialize<T>(respJson, JsonOpts);
            return parsed ?? throw new InvalidOperationException("Failed to deserialize command response.");
        });
    }

    public Task<SelfInfo> GetSelfInfoAsync() =>
        SendCommandAsync<SelfInfo>(new { type = "get_self_info" });

    public Task<AppSettings> GetSettingsAsync() =>
        SendCommandAsync<AppSettings>(new { type = "get_settings" });

    public Task<AppSettings> UpdateSettingsAsync(AppSettings settings) =>
        SendCommandAsync<AppSettings>(new { type = "update_settings", settings });

    public Task<JsonElement> SetStealthModeAsync(bool enabled) =>
        SendCommandAsync<JsonElement>(new { type = "set_stealth_mode", enabled });

    public Task<List<PeerRecord>> ListPeersAsync() =>
        SendCommandAsync<List<PeerRecord>>(new { type = "list_peers" });

    public Task<JsonElement> RemovePeerAsync(string endpointId) =>
        SendCommandAsync<JsonElement>(new { type = "remove_peer", endpoint_id = endpointId });

    public Task<PeerRecord> UpdatePeerAsync(
        string endpointId,
        string permission,
        FolderMapping folderMapping,
        string? displayName = null) =>
        SendCommandAsync<PeerRecord>(new
        {
            type = "update_peer",
            endpoint_id = endpointId,
            permission,
            folder_mapping = folderMapping,
            display_name = displayName
        });

    public Task<InviteTicketResponse> CreateInviteTicketAsync() =>
        SendCommandAsync<InviteTicketResponse>(new { type = "create_invite_ticket" });

    public Task<PairResult> PairWithTicketAsync(
        string ticket,
        string permission = TeleportPermissions.FullPortal,
        FolderMapping? folderMapping = null) =>
        SendCommandAsync<PairResult>(new
        {
            type = "pair_with_ticket",
            ticket,
            permission,
            folder_mapping = folderMapping
        });

    public Task<PairResult> PairWithNearbyAsync(
        NearbyPeer peer,
        string permission = TeleportPermissions.FullPortal,
        FolderMapping? folderMapping = null)
    {
        var payload = new
        {
            endpoint_id = peer.EndpointId,
            direct_addrs = peer.Addrs,
            display_name = peer.DisplayName,
            pair_secret = "nearby-" + Guid.NewGuid().ToString("N")
        };
        string json = JsonSerializer.Serialize(payload, JsonOpts);
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return PairWithTicketAsync("teleport://pair/" + b64, permission, folderMapping);
    }

    public Task<JsonElement> AcceptPairAsync(string endpointId, string permission, FolderMapping folderMapping) =>
        SendCommandAsync<JsonElement>(new
        {
            type = "accept_pair",
            endpoint_id = endpointId,
            permission,
            folder_mapping = folderMapping
        });

    public Task<JsonElement> RejectPairAsync(string endpointId, string? reason = null) =>
        SendCommandAsync<JsonElement>(new
        {
            type = "reject_pair",
            endpoint_id = endpointId,
            reason
        });

    public Task<PathTelemetry> GetPeerTelemetryAsync(string endpointId) =>
        SendCommandAsync<PathTelemetry>(new { type = "get_peer_telemetry", endpoint_id = endpointId });

    public Task<DirListingResult> ListLocalDirAsync(string relPath = "", string? endpointId = null) =>
        SendCommandAsync<DirListingResult>(new { type = "list_local_dir", rel_path = relPath, endpoint_id = endpointId });

    public Task<DirListingResult> ListRemoteDirAsync(string endpointId, string relPath = "") =>
        SendCommandAsync<DirListingResult>(new { type = "list_remote_dir", endpoint_id = endpointId, rel_path = relPath });

    public Task<JsonElement> SubscribeRemoteWatchAsync(string endpointId) =>
        SendCommandAsync<JsonElement>(new { type = "subscribe_remote_watch", endpoint_id = endpointId });

    public Task<JsonElement> CreateRemoteDirAsync(string endpointId, string relPath) =>
        SendCommandAsync<JsonElement>(new { type = "create_remote_dir", endpoint_id = endpointId, rel_path = relPath });

    public Task<JsonElement> DeleteRemoteEntryAsync(string endpointId, string relPath) =>
        SendCommandAsync<JsonElement>(new { type = "delete_remote_entry", endpoint_id = endpointId, rel_path = relPath });

    public Task<JsonElement> PushFileAsync(string endpointId, string localPath, string remoteRelPath, string? transferId = null) =>
        SendCommandAsync<JsonElement>(new
        {
            type = "push_file",
            endpoint_id = endpointId,
            local_path = localPath,
            remote_rel_path = remoteRelPath,
            transfer_id = transferId
        });

    public Task<JsonElement> PullFileAsync(string endpointId, string remoteRelPath, string localDestPath, string? transferId = null) =>
        SendCommandAsync<JsonElement>(new
        {
            type = "pull_file",
            endpoint_id = endpointId,
            remote_rel_path = remoteRelPath,
            local_dest_path = localDestPath,
            transfer_id = transferId
        });

    public Task<JsonElement> CancelTransferAsync(string transferId) =>
        SendCommandAsync<JsonElement>(new { type = "cancel_transfer", transfer_id = transferId });

    public Task<List<TransferHistoryRecord>> GetTransferHistoryAsync(uint limit = 100) =>
        SendCommandAsync<List<TransferHistoryRecord>>(new { type = "get_transfer_history", limit });

    public Task<JsonElement> ExportDiagnosticsAsync() =>
        SendCommandAsync<JsonElement>(new { type = "export_diagnostics" });

    public Task<ThumbnailPayload> GetRemoteThumbnailAsync(string endpointId, string relPath, uint maxPx = 256) =>
        SendCommandAsync<ThumbnailPayload>(new
        {
            type = "get_remote_thumbnail",
            endpoint_id = endpointId,
            rel_path = relPath,
            max_px = maxPx
        });

    public Task<JsonElement> BeamTextAsync(string endpointId, string text) =>
        SendCommandAsync<JsonElement>(new
        {
            type = "beam_text",
            endpoint_id = endpointId,
            text
        });

    public Task<JsonElement> RespondIncomingTransferAsync(string transferId, bool accept) =>
        SendCommandAsync<JsonElement>(new
        {
            type = "respond_incoming_transfer",
            transfer_id = transferId,
            accept
        });

    public Task<JsonElement> ReconnectPeersAsync() =>
        SendCommandAsync<JsonElement>(new { type = "reconnect_peers" });

    public TeleportPullStream OpenPullStream(string endpointId, string remoteRelPath, ulong offset = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IntPtr streamPtr = NativeMethods.teleport_pull_open(
            _handle,
            endpointId,
            remoteRelPath,
            offset,
            out ulong totalSize,
            out IntPtr errPtr);
        if (streamPtr == IntPtr.Zero)
        {
            string err = NativeMethods.TakeString(errPtr);
            throw new IOException($"Failed to open remote pull stream: {err}");
        }
        return new TeleportPullStream(streamPtr, totalSize);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            IntPtr h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (h != IntPtr.Zero)
            {
                NativeMethods.teleport_engine_stop(h);
            }
            if (_callbackPin.IsAllocated)
            {
                _callbackPin.Free();
            }
        }
    }
}
