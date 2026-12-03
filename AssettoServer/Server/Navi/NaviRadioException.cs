using System;

namespace AssettoServer.Server.Navi;

public enum NaviRadioProblem
{
    /// <summary>The address isn't an HLS playlist</summary>
    NotHls,
    /// <summary>Encrypted HLS or DRM: never decrypted</summary>
    Encrypted,
    /// <summary>Audio the relay can't hand on (AC-3, Opus, xHE-AAC, an unknown container, ...)</summary>
    Unsupported,
    /// <summary>A host of the deny list, a scheme other than http(s), or a mode that doesn't allow the address</summary>
    Denied,
    /// <summary>Loopback, private, link-local, multicast or this server's own address</summary>
    PrivateAddress,
    /// <summary>A playlist or segment over the size limit</summary>
    TooLarge,
    /// <summary>The station's server failed: an error status, a timeout, too many redirects</summary>
    Upstream,
    /// <summary>The relay fetches as many stations as it may</summary>
    Busy
}

/// <summary>ACGarage (Navi radio relay): why a station can't be relayed. The message never holds a whole address</summary>
public sealed class NaviRadioException : Exception
{
    public NaviRadioProblem Problem { get; }

    public NaviRadioException(NaviRadioProblem problem, string message, Exception? inner = null) : base(message, inner)
    {
        Problem = problem;
    }

    /// <summary>The HTTP status the game gets when nothing was sent yet</summary>
    public int Status => Problem switch
    {
        NaviRadioProblem.Denied or NaviRadioProblem.PrivateAddress or NaviRadioProblem.Encrypted => 403,
        NaviRadioProblem.NotHls or NaviRadioProblem.Unsupported => 415,
        NaviRadioProblem.Busy => 503,
        _ => 502
    };

    /// <summary>A refusal of the station itself (not a passing failure): tried again it fails again</summary>
    public bool IsRefusal => Problem is NaviRadioProblem.NotHls or NaviRadioProblem.Encrypted or NaviRadioProblem.Unsupported or NaviRadioProblem.Denied
        or NaviRadioProblem.PrivateAddress;
}
