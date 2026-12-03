using System;
using System.Globalization;
using System.Numerics;
using AssettoServer.Network.Http.Authentication;
using AssettoServer.Server.Navi;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AssettoServer.Network.Http;

/// <summary>
/// ACGarage (Navi): the in-game car navigation. Answers are JSON, or with format=lua the same as a Lua table for
/// the script's stringify.parse; gzip when the client accepts it. 404 when Navi is off.
/// </summary>
[ApiController]
[Route("/acg/navi")]
public class NaviController : ControllerBase
{
    private const string LuaType = "text/x-lua";
    private const string JsonType = "application/json";
    /// <summary>A car slower than this has no heading worth using: it may be parked any way</summary>
    private const float HeadingMinSpeedMs = 3;

    private readonly NaviService _navi;

    public NaviController(NaviService navi)
    {
        _navi = navi;
    }

    /// <summary>Settings, what this server offers and the landmarks. For anyone</summary>
    [HttpGet("info")]
    public IActionResult GetInfo(string? format = null)
    {
        if (!_navi.Enabled) return NotFound();
        return Answer(_navi.Info(), null, format);
    }

    /// <summary>
    /// The road map. For anyone. With v=&lt;hash of info&gt; it may be cached for good. parts=1: lines of at most 60 KB,
    /// each a document of its own (the head, then lists of edges), so the script can read one per frame.
    /// </summary>
    [HttpGet("graph")]
    public IActionResult GetGraph(string? v = null, string? format = null, int parts = 0)
    {
        if (!_navi.Enabled) return NotFound();
        if (_navi.GraphAnswer(WantsLua(format), parts != 0) is not { } answer) return NotFound();

        Response.Headers.CacheControl = v == _navi.GraphHash ? "public, max-age=31536000, immutable" : "no-cache";
        Response.Headers.ETag = $"\"{_navi.GraphHash}\"";
        return Answer(answer.Bytes, answer.Gzip, format);
    }

    /// <summary>
    /// A route for the player who asks (X-Car-Id and X-Api-Key, as the server's other Lua requests): to=x,z or x,y,z
    /// (a pin), or lm=&lt;landmark id&gt;. It starts at the player's car, on a lane that runs the way the car moves;
    /// from=x,z or x,y,z says another place, dir=dx,dz the way the car faces (the server only knows it for a moving
    /// car). exact=1: only the lane nearest to the pin, not the road near it that is quickest to reach. line=0 leaves
    /// the line out (the edges of the graph have it too).
    /// </summary>
    [HttpGet("route")]
    [Authorize(AuthenticationSchemes = ACClientAuthenticationSchemeOptions.Scheme)]
    public IActionResult GetRoute(string? to = null, int? lm = null, string? from = null, string? dir = null, int exact = 0, int line = 1, string? format = null)
    {
        if (!_navi.Enabled) return NotFound();
        var client = (User.Identity as ACClientClaimsIdentity)?.Client;
        if (client == null) return Unauthorized();

        if (!_navi.RouteLimiter.TryAcquire(client.SessionId, Environment.TickCount64, out long retryAfter))
        {
            Response.Headers.RetryAfter = ((retryAfter + 999) / 1000).ToString(CultureInfo.InvariantCulture);
            return StatusCode(429);
        }

        Vector3 destination;
        bool destinationHasHeight;
        int landmark = -1;
        if (lm is { } id)
        {
            if (id < 0 || id >= _navi.Landmarks.Count || _navi.Landmarks[id].Points.Count == 0) return BadRequest();
            landmark = id;
            destination = _navi.Landmarks[id].Points[0].Position;
            destinationHasHeight = true;
            exact = 1;
        }
        else if (!TryPosition(to, out destination, out destinationHasHeight))
        {
            return BadRequest();
        }

        Vector3 start;
        bool startHasHeight;
        Vector3? heading = null;
        if (from != null)
        {
            if (!TryPosition(from, out start, out startHasHeight)) return BadRequest();
        }
        else
        {
            var status = client.EntryCar.Status;
            start = status.Position;
            startHasHeight = true;
            if (status.Velocity.Length() >= HeadingMinSpeedMs) heading = status.Velocity;
        }

        if (dir != null)
        {
            if (!TryPosition(dir, out var direction, out bool three) || three) return BadRequest();
            heading = direction;
        }

        var answer = _navi.Route(start, startHasHeight, heading, destination, destinationHasHeight, exact != 0, landmark);
        return Answer(NaviJson.Route(answer, line != 0), null, format);
    }

    private const string Forever = "public, max-age=31536000, immutable";

    /// <summary>With r=&lt;rev of info&gt; the answer may be cached for good: a changed pack, or a changed fallback of it, has another rev</summary>
    private void CacheByRevision(NaviVoice voice, NaviVoicePack pack, string? r)
    {
        string revision = voice.Revision(pack);
        Response.Headers.CacheControl = r == revision ? Forever : "no-cache";
        Response.Headers.ETag = $"\"{revision}\"";
    }

    /// <summary>The voice pack for the script: its names and its clips with their lengths in milliseconds. For anyone</summary>
    [HttpGet("voice/{pack}/manifest.json")]
    public IActionResult GetVoiceManifest(string pack, string? r = null, string? format = null)
    {
        if (!_navi.Enabled || _navi.Voice is not { } voice || voice.Find(pack) is not { } found) return NotFound();
        CacheByRevision(voice, found, r);
        return Answer(voice.Manifest(found), null, format);
    }

    /// <summary>One clip of a voice pack (the pack's own or its fallback's): clips/&lt;clip id&gt;.mp3 or .wav. For anyone</summary>
    [HttpGet("voice/{pack}/clips/{file}")]
    public IActionResult GetVoiceClip(string pack, string file, string? r = null)
    {
        if (!_navi.Enabled || _navi.Voice is not { } voice || voice.Find(pack) is not { } found) return NotFound();
        if (ClipIds(file, found) is not { Length: 1 } clip || voice.ClipFile(found, clip[0]) is not { } path || !System.IO.File.Exists(path)) return NotFound();
        CacheByRevision(voice, found, r);
        return PhysicalFile(System.IO.Path.GetFullPath(path), found.ContentType, enableRangeProcessing: true);
    }

    /// <summary>The tone before guidance (<see cref="NaviChime"/>), with or without a voice pack. For anyone; with r=&lt;its rev in info&gt; it may be cached for good</summary>
    [HttpGet("chime.wav")]
    public IActionResult GetChime(string? r = null)
    {
        if (!_navi.Enabled) return NotFound();
        Response.Headers.CacheControl = r == NaviChime.Revision ? Forever : "no-cache";
        Response.Headers.ETag = $"\"{NaviChime.Revision}\"";
        return File(NaviChime.Wav, "audio/wav", enableRangeProcessing: true);
    }

    /// <summary>Who made the voice, as the pack says it</summary>
    [HttpGet("voice/{pack}/CREDITS.txt")]
    public IActionResult GetVoiceCredits(string pack)
    {
        if (!_navi.Enabled || _navi.Voice?.Find(pack) is not { } found) return NotFound();
        string path = System.IO.Path.Join(found.Folder, "CREDITS.txt");
        if (!System.IO.File.Exists(path)) return NotFound();
        return PhysicalFile(System.IO.Path.GetFullPath(path), "text/plain; charset=utf-8");
    }

    /// <summary>
    /// A sentence as one audio file: the clips joined in order, say/&lt;pack&gt;/&lt;clip id&gt;,&lt;clip id&gt;,....mp3
    /// (or .wav), at most <see cref="NaviVoice.MaxSentenceClips"/>. The script plays it with one player, without gaps
    /// between the clips. 404 when no pack has a clip: the script only asks for clips of the manifest.
    /// </summary>
    [HttpGet("say/{pack}/{file}")]
    public IActionResult GetSentence(string pack, string file, string? r = null)
    {
        if (!_navi.Enabled || _navi.Voice is not { } voice || voice.Find(pack) is not { } found) return NotFound();
        if (ClipIds(file, found) is not { } clips || voice.Say(found, clips) is not { } audio) return NotFound();
        CacheByRevision(voice, found, r);
        return File(audio, found.ContentType, enableRangeProcessing: true);
    }

    /// <summary>The same with the pack and the clips as a query: say?v=&lt;pack&gt;&amp;c=&lt;clip id&gt;,&lt;clip id&gt;</summary>
    [HttpGet("say")]
    public IActionResult GetSentenceByQuery(string? v = null, string? c = null, string? r = null)
    {
        if (!_navi.Enabled || _navi.Voice is not { } voice || (string.IsNullOrEmpty(v) ? voice.Pack : voice.Find(v)) is not { } found) return NotFound();
        return GetSentence(found.Id, $"{c}.{found.Format}", r);
    }

    /// <summary>"a,b.mp3": the clip ids of a file name with the pack's extension, null for anything else</summary>
    private static string[]? ClipIds(string? file, NaviVoicePack pack)
    {
        string extension = "." + pack.Format;
        if (file == null || !file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return null;
        var ids = file[..^extension.Length].Split(',');
        return Array.TrueForAll(ids, NaviVoicePack.IsClipId) ? ids : null;
    }

    /// <summary>"x,z" or "x,y,z"</summary>
    private static bool TryPosition(string? text, out Vector3 position, out bool hasHeight)
    {
        position = default;
        hasHeight = false;
        var parts = (text ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length is not (2 or 3)) return false;

        Span<float> v = stackalloc float[3];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !float.IsFinite(v[i])) return false;
        }

        hasHeight = parts.Length == 3;
        position = hasHeight ? new Vector3(v[0], v[1], v[2]) : new Vector3(v[0], 0, v[1]);
        return true;
    }

    private bool WantsLua(string? format) =>
        string.Equals(format, "lua", StringComparison.OrdinalIgnoreCase)
        || (format == null && Request.Headers.Accept.ToString().Contains(LuaType, StringComparison.OrdinalIgnoreCase));

    private FileContentResult Answer(byte[] json, byte[]? gzip, string? format)
    {
        bool lua = WantsLua(format);
        // The graph comes in the asked form already; the small answers are made as JSON
        byte[] body = lua && gzip == null ? NaviJson.ToLua(json) : json;

        Response.Headers.Vary = "Accept, Accept-Encoding";
        if (Request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase) && (gzip != null || body.Length >= 1024))
        {
            body = gzip ?? NaviJson.Gzip(body);
            Response.Headers.ContentEncoding = "gzip";
        }

        return File(body, lua ? LuaType : JsonType);
    }
}
