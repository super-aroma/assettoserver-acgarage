using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Numerics;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;
using AssettoServer.Shared.Network.Packets.Incoming;
using Serilog;

namespace AssettoServer.Server.Navi;

/// <summary>
/// ACGarage (Navi): the in-game side of the navigation. Serves acg_navi.lua (a CSP online script of its own next to
/// the HUD's, so a fault in one does not take the other down) when the navi is on, and answers its online events:
/// the hello and the teleport requests. Needs EnableClientMessages; the map and routes go over HTTP (NaviController).
/// </summary>
public sealed class NaviOnline : INaviWorld
{
    public const string ScriptName = "acg_navi.lua";
    public const string ScriptResource = "AssettoServer.Server.Navi.acg_navi.lua";

    private readonly NaviService _navi;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    private readonly PoliceService _police;
    private readonly ConcurrentDictionary<ACTcpClient, byte> _clients = new();
    private readonly List<AiState> _aiStates = [];

    public NaviOnline(ACServerConfiguration configuration, NaviService navi, CSPServerScriptProvider scriptProvider, CSPClientMessageTypeManager messageTypes,
        EntryCarManager entryCarManager, SessionManager sessionManager, PoliceService police)
    {
        _navi = navi;
        _entryCarManager = entryCarManager;
        _sessionManager = sessionManager;
        _police = police;
        Teleports = new NaviTeleports(navi, this);

        Available = navi.Enabled && configuration.Extra.EnableClientMessages;
        if (!Available) return;

        scriptProvider.AddScript(Script(), ScriptName, ScriptConfiguration(configuration.Extra.Driving.Language));
        messageTypes.RegisterOnlineEvent<NaviHelloPacket>(OnHello);
        messageTypes.RegisterOnlineEvent<NaviTeleportPacket>(OnTeleport);
        entryCarManager.ClientConnected += OnClientConnected;
        entryCarManager.ClientDisconnected += OnClientDisconnected;
        Log.Information("Navi: the in-game window is served to the players ({Script}); teleport {Teleport}, voice pack {Pack}",
            ScriptName, NaviJson.TeleportName(navi.TeleportMode), navi.Voice?.Pack?.Id ?? "none");
    }

    /// <summary>The script is served to the players</summary>
    public bool Available { get; }
    public NaviTeleports Teleports { get; }

    /// <summary>The script as it is built into the server</summary>
    public static byte[] Script()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ScriptResource)!;
        using var memory = new System.IO.MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>
    /// Values the script reads with ac.configValues (plain words only: the section is INI). The language is the
    /// HUD's (Driving.Language). Everything else the script asks /acg/navi/info for.
    /// </summary>
    public static Dictionary<string, object> ScriptConfiguration(string? language) => new()
    {
        ["language"] = language == "en" ? "en" : "ja",
        ["directionSign"] = TeleportCarPacket.DirectionSign
    };

    public bool IsActive(ACTcpClient? client) => client != null && _clients.ContainsKey(client);

    private void OnClientConnected(ACTcpClient client, EventArgs args)
    {
        Teleports.Joined(client.EntryCar);
        client.EntryCar.PositionUpdateReceived += OnPositionUpdate;
        client.Collision += OnCollision;
    }

    private void OnClientDisconnected(ACTcpClient client, EventArgs args)
    {
        client.EntryCar.PositionUpdateReceived -= OnPositionUpdate;
        client.Collision -= OnCollision;
        _clients.TryRemove(client, out _);
    }

    private void OnPositionUpdate(EntryCar car, in PositionUpdateIn update) => Teleports.Moved(car, update.Velocity);

    private void OnCollision(ACTcpClient client, CollisionEventArgs args)
    {
        // Walls don't count: "leaving the scene" is about another car
        if (args.TargetCar is not { } target) return;
        Teleports.Contact(client.EntryCar);
        if (!target.AiControlled) Teleports.Contact(target);
    }

    private void OnHello(ACTcpClient client, NaviHelloPacket hello)
    {
        if (hello.State == 0)
        {
            if (_clients.TryRemove(client, out _)) Log.Information("Navi: the window of {Name} failed", client.Name);
            return;
        }

        // A hello handled after the client left would keep it here for good
        if (!client.IsConnected || client.IsDisconnectRequested) return;
        bool added = _clients.TryAdd(client, hello.Version);
        if (!client.IsConnected)
        {
            _clients.TryRemove(client, out _);
            return;
        }

        if (added) Log.Debug("Navi: script of {Name} ready (version {Version})", client.Name, hello.Version);
        // Again on every hello: the script repeats it until the key has come
        client.SendPacket(new NaviKeyPacket { Key = client.ApiKey });
    }

    private void OnTeleport(ACTcpClient client, NaviTeleportPacket request)
    {
        if (!client.HasSentFirstUpdate) return;
        var car = client.EntryCar;
        var answer = Teleports.Request(car, request);
        client.SendPacket(answer);

        var result = (NaviTeleportResult)answer.Result;
        if (result != NaviTeleportResult.Ok)
        {
            Log.Debug("Navi: teleport of {Name} refused: {Result}, wait {Wait} s", client.Name, result, answer.Wait);
            return;
        }

        string place = request.Landmark != NaviTeleports.FreePoint ? _navi.Landmarks[request.Landmark].Group : "a point of the map";
        Log.Information("Navi: {Name} ({SessionId}) teleports to {Place} (x {X:F0} z {Z:F0})", client.Name, client.SessionId, place, answer.Position.X, answer.Position.Z);

        // For a few seconds nobody runs into the car that appears (for the players whose CSP can do that)
        int ghost = Math.Clamp(_navi.Params.TeleportGhostSeconds, 0, byte.MaxValue);
        if (ghost == 0) return;
        var packet = new NaviGhostPacket { Car = car.SessionId, Seconds = (byte)ghost };
        foreach (var other in _clients.Keys)
        {
            if (other.IsConnected) other.SendPacket(packet);
        }
    }

    long INaviWorld.Now => _sessionManager.ServerTimeMilliseconds;

    bool INaviWorld.StopInProgress(EntryCar car) => _police.Enabled && _police.IsStopInProgress(car);

    void INaviWorld.OtherCars(EntryCar except, List<Vector3> into)
    {
        foreach (var car in _entryCarManager.EntryCars)
        {
            if (car == except) continue;
            if (car.AiControlled)
            {
                _aiStates.Clear();
                car.CopyAiStates(_aiStates);
                foreach (var state in _aiStates)
                {
                    if (state.Initialized) into.Add(state.Status.Position);
                }
            }
            else if (car.Client is { HasSentFirstUpdate: true })
            {
                into.Add(car.Status.Position);
            }
        }
    }
}
