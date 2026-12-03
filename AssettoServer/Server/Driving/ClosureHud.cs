using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;
using Serilog;

namespace AssettoServer.Server.Driving;

// Online events of the cones script (acg_closures.lua): the Lua side declares the same fields with the same names and types

/// <summary>Client to server: the cones script runs</summary>
[OnlineEvent(Key = "ACG_ClosuresHello")]
public class ClosureHelloPacket : OnlineEvent<ClosureHelloPacket>
{
    [OnlineEventField(Name = "version")]
    public byte Version;
}

/// <summary>Cones and the arrow board of one roadworks closure; Count 0 removes them</summary>
[OnlineEvent(Key = "ACG_Closure")]
public class ClosureConesPacket : OnlineEvent<ClosureConesPacket>
{
    /// <summary>Cones of a closure at most (CSP: the whole event in 175 bytes)</summary>
    public const int MaxCones = 12;

    /// <summary>Positions on the road, the first cone the traffic meets first</summary>
    [OnlineEventField(Name = "cones", Size = MaxCones)]
    public Vector3[] Cones = new Vector3[MaxCones];
    /// <summary>The arrow board: its foot in the middle of the closed lane, it faces the traffic and points to the open lane</summary>
    [OnlineEventField(Name = "arrow")]
    public Vector3 Arrow;
    /// <summary>Tenths of a second since the cones were set: they appear one after the other in the first ConesSeconds</summary>
    [OnlineEventField(Name = "age")]
    public ushort Age;
    [OnlineEventField(Name = "id")]
    public byte Id;
    [OnlineEventField(Name = "count")]
    public byte Count;
}

/// <summary>
/// ACGarage (Driving.Closures.Cones): the cones and the arrow board of the roadworks, drawn by acg_closures.lua (CSP
/// online script, visual only: nothing physical is added to the road). A client gets the closures once its script
/// said hello. Needs EnableClientMessages.
/// </summary>
public sealed class ClosureHud
{
    public const string ScriptName = "acg_closures.lua";

    private readonly ConcurrentDictionary<ACTcpClient, bool> _clients = new();

    public ClosureHud(ACServerConfiguration configuration, CSPServerScriptProvider scriptProvider, CSPClientMessageTypeManager messageTypes, EntryCarManager entryCarManager)
    {
        var driving = configuration.Extra.Driving;
        var closures = driving.Closures;
        bool wanted = driving.IsActive && closures.Enabled && closures.Roadworks && closures.Cones && configuration.Extra.EnableAi;
        Available = wanted && configuration.Extra.EnableClientMessages;
        if (wanted && !configuration.Extra.EnableClientMessages)
            Log.Information("Closures: the cones need EnableClientMessages, roadworks show their vehicles only");
        if (!Available) return;

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AssettoServer.Server.Driving.acg_closures.lua")!;
        scriptProvider.AddScript(stream, ScriptName);
        messageTypes.RegisterOnlineEvent<ClosureHelloPacket>(OnHello);
        entryCarManager.ClientDisconnected += (client, _) => _clients.TryRemove(client, out bool _);
    }

    /// <summary>The script is served to the players</summary>
    public bool Available { get; }

    /// <summary>A client's script said hello: it gets the cones of the closures there are</summary>
    public event Action<ACTcpClient>? Ready;

    private void OnHello(ACTcpClient client, ClosureHelloPacket hello)
    {
        if (!client.IsConnected || client.IsDisconnectRequested) return;
        bool added = _clients.TryAdd(client, true);
        if (!client.IsConnected)
        {
            _clients.TryRemove(client, out _);
            return;
        }
        if (added) Log.Debug("Closures: cones script of {Name} ready (version {Version})", client.Name, hello.Version);
        Ready?.Invoke(client);
    }

    /// <summary>To every client whose script runs</summary>
    public void Broadcast(ClosureConesPacket packet)
    {
        foreach (var client in _clients.Keys)
        {
            if (client.IsConnected) client.SendPacket(packet);
        }
    }

    public void Send(ACTcpClient client, ClosureConesPacket packet)
    {
        if (_clients.ContainsKey(client)) client.SendPacket(packet);
    }

    /// <summary>The packet of a closure: its cones (at most MaxCones), the arrow board, the time since they were set</summary>
    public static ClosureConesPacket Packet(Closure closure, long now, bool show)
    {
        var packet = new ClosureConesPacket { Id = (byte)closure.Id, Arrow = closure.Arrow };
        if (!show || closure.PlacedAt <= 0) return packet;

        int count = Math.Min(closure.Cones.Length, ClosureConesPacket.MaxCones);
        Array.Copy(closure.Cones, packet.Cones, count);
        packet.Count = (byte)count;
        packet.Age = HudEncode.Tenths(now - closure.PlacedAt);
        return packet;
    }
}
