using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

[ApiController]
[Route("api/bakery")]
public class BakeryController : ControllerBase
{
    private readonly BakeryService _bakery;

    public BakeryController(BakeryService bakery)
    {
        _bakery = bakery;
    }

    // GET: api/bakery/today
    [HttpGet("today")]
    public async Task<IActionResult> GetToday()
    {
        var loaves = await _bakery.GetTodayLoavesAsync();
        return Ok(new { date = BakeryService.Today, published = loaves.Count > 0, loaves });
    }

    // POST: api/bakery/reserve
    [HttpPost("reserve")]
    public async Task<IActionResult> Reserve([FromBody] ReserveRequest request)
    {
        var name = CleanName(request.Name);
        if (name == null) return BadRequest(new { error = "Please enter your name (up to 40 letters)." });

        switch (await _bakery.ReserveAsync(request.LoafId, name))
        {
            case ReserveOutcome.Reserved:
                return Ok(await _bakery.GetReservationAsync(name));
            case ReserveOutcome.LoafTaken:
                return Conflict(new { error = "Sorry, that loaf was just reserved. Please pick another." });
            case ReserveOutcome.AlreadyHasOne:
                return Conflict(new { error = "You already have a loaf reserved today." });
            default:
                return NotFound(new { error = "That loaf is not available today." });
        }
    }

    // GET: api/bakery/my-reservation?name=...
    [HttpGet("my-reservation")]
    public async Task<IActionResult> GetMyReservation([FromQuery] string? name)
    {
        var cleanName = CleanName(name);
        if (cleanName == null) return BadRequest(new { error = "Please enter your name (up to 40 letters)." });

        return Ok(new { reservation = await _bakery.GetReservationAsync(cleanName) });
    }

    // POST: api/bakery/cancel
    [HttpPost("cancel")]
    public async Task<IActionResult> Cancel([FromBody] NameRequest request)
    {
        var name = CleanName(request.Name);
        if (name == null) return BadRequest(new { error = "Please enter your name (up to 40 letters)." });

        return await _bakery.CancelAsync(name)
            ? Ok(new { cancelled = true })
            : NotFound(new { error = "You have no reservation today." });
    }

    // GET: api/bakery/baker/reservations
    [HttpGet("baker/reservations")]
    public async Task<IActionResult> GetAllReservations()
    {
        return Ok(await _bakery.GetAllTodayReservationsAsync());
    }

    // POST: api/bakery/baker/publish
    [HttpPost("baker/publish")]
    public async Task<IActionResult> PublishToday()
    {
        return await _bakery.PublishTodayAsync()
            ? Ok(new { published = true, count = BakeryService.LoavesPerDay })
            : Conflict(new { error = "Today's loaves are already online." });
    }

    // POST: api/bakery/baker/race
    [HttpPost("baker/race")]
    public async Task<IActionResult> FireTogether()
    {
        return Ok(await _bakery.FireTogetherAsync(buyers: 50, loaves: 2));
    }

    private static string? CleanName(string? name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > 40 ? null : trimmed;
    }
}
