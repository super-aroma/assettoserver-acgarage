using System.Collections.Generic;
using System.Linq;
using AssettoServer.Server;
using AssettoServer.Server.Driving;
using Microsoft.AspNetCore.Mvc;

namespace AssettoServer.Network.Http;

/// <summary>ACGarage (Driving): rankings of an official server, names only (no Steam IDs), and the cars of any server for the AC Garage app</summary>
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

    /// <summary>
    /// The cars players can take, by class and police, the classes on sale and whether the server is official. On every
    /// server: the app's server browser shows the cars of community servers too (no classes or police there)
    /// </summary>
    [HttpGet("cars")]
    public ActionResult<CarsInfo> GetCars()
    {
        var slots = _entryCarManager.EntryCars.Where(c => c.AiMode != AiMode.Fixed).Select(c => new CarSlot(c.Model, c.Tier, c.IsPoliceSlot));
        return Ok(CarSlots.Info(_driving.Params, slots));
    }
}
