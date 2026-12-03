using System.Numerics;

namespace AssettoServer.Network.ClientMessages;

/// <summary>Moves the player's car, handled by assettoserver.lua (backported from 0.0.55)</summary>
[OnlineEvent(Key = "AS_TeleportCar")]
public class TeleportCarPacket : OnlineEvent<TeleportCarPacket>
{
    /// <summary>
    /// What CSP's physics.setCarPosition takes as its direction, as a factor of the way the car is to face. -1: the
    /// opposite, as CSP's own debug app passes it (-cameraLook) and upstream AssettoServer sends it (-forward of the
    /// lane). The one place to change if cars end up facing backwards: /tp and the navi's teleport (acg_navi.lua gets
    /// it with its settings and shows it on its diagnostics page) both use it.
    /// </summary>
    public const int DirectionSign = -1;

    [OnlineEventField(Name = "position")]
    public Vector3 Position;
    [OnlineEventField(Name = "direction")]
    public Vector3 Direction;
    [OnlineEventField(Name = "velocity")]
    public Vector3 Velocity;
}
