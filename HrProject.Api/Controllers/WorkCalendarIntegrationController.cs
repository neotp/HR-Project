using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace HrProject.Api.Controllers;

[ApiController]
[Authorize(Policy = "WorkCalendarIntegrationRead")]
[Route("api/integrations/work-calendar")]
public sealed class WorkCalendarIntegrationController(NpgsqlDataSource dataSource) : ControllerBase
{
    [HttpPost]
    [Produces("application/json")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> CheckWorkDay([FromBody] WorkDayRequest request, CancellationToken cancellationToken)
    {
        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var workDate))
            return BadRequest("Please provide date in yyyy-MM-dd format.");

        await using var command = dataSource.CreateCommand("""
            SELECT public.is_working_day(@date)
            """);
        command.Parameters.AddWithValue("date", workDate);
        var isWorkingDay = (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
        return Ok(new { code = "success", message = isWorkingDay ? "work" : "holiday" });
    }

    public sealed record WorkDayRequest(string? Date);
}
