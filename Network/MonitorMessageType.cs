namespace AtlasRoguesServer.Network;

/// <summary>
/// Exact 0-based message IDs matching MonitorGameServerInsightMessages.MessageTypes (20 entries).
/// </summary>
public enum MonitorMessageType : short
{
    RegisterGameServerRequest = 0,
    RegisterGameServerResponse = 1,
    UnregisterGameServerRequest = 2,
    UnregisterGameServerResponse = 3,
    LaunchGameRequest = 4,
    LaunchGameResponse = 5,
    JoinGameServerRequest = 6,
    JoinGameServerResponse = 7,
    JoinGameAsObserverRequest = 8,
    JoinGameAsObserverResponse = 9,
    ShutdownGameRequest = 10,
    ServerGameStatusNotification = 11,
    ServerGameMetricsNotification = 12,
    ServerGameSummaryNotification = 13,
    DisconnectPlayerRequest = 14,
    PlayerDisconnectedNotification = 15,
    ReconnectPlayerRequest = 16,
    ReconnectPlayerResponse = 17,
    MonitorHeartbeatNotification = 18,
    MonitorHeartbeatResponse = 19
}
