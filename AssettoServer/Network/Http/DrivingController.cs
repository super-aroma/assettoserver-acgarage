using System.Collections.Generic;
using AssettoServer.Server.Driving;
using Microsoft.AspNetCore.Mvc;

namespace AssettoServer.Network.Http;

/// <summary>ACGarage (Driving): rankings of this server, names only (no Steam IDs)</summary>
[ApiController]
[Route("/acg")]
public class DrivingController : ControllerBase
{
    private readonly DrivingService _driving;

    public DrivingController(DrivingService driving)
    {
        _driving = driving;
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
}
