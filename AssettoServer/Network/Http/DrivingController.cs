using System.Collections.Generic;
using System.Linq;
using AssettoServer.Server;
using AssettoServer.Server.Driving;
using Microsoft.AspNetCore.Mvc;

namespace AssettoServer.Network.Http;

/// <summary>ACGarage (Driving): rankings of this server, names only (no Steam IDs), and its cars for the AC Garage app</summary>
[ApiController]
[Route("/acg")]
public class DrivingController : ControllerBase
{
    private readonly DrivingService _driving;
    private readonly EntryCarManager _entryCarManager;

    public DrivingController(DrivingService driving, EntryCarManager entryCarManager)
    {
        _driving = driving;
        _entryCarManager = entryCarManager;
    }

    [HttpGet("drivers")]
    public ActionResult<IReadOnlyList<DriverRow>> GetDrivers(int limit = 50)
    {
        if (!_driving.Enabled) return NotFound();
        return Ok(_driving.TopDrivers(limit));
    }

    [HttpGet("laps")]
    public ActionResult<IReadOnlyList<LapTable>> GetLaps(int limit = 20)
    {
        if (!_driving.Enabled) return NotFound();
        return Ok(_driving.Laps(limit));
    }

    /// <summary>The cars players can take, by class and police, the classes on sale and whether the server is official</summary>
    [HttpGet("cars")]
    public ActionResult<CarsInfo> GetCars()
    {
        if (!_driving.Enabled) return NotFound();
        var p = _driving.Params;
        var slots = _entryCarManager.EntryCars.Where(c => c.AiMode != AiMode.Fixed).Select(c => new CarSlot(c.Model, c.Tier, c.IsPoliceSlot));
        return Ok(new CarsInfo(p.Online.Kind, p.Tiers.Select(t => new TierRow(t.Id, t.Price)).ToList(), CarSlots.Group(slots, p.Tiers),
            p.Ranking.IsOfficial ? new OnlineServer(true, p.Ranking.ServerId) : null));
    }
}
