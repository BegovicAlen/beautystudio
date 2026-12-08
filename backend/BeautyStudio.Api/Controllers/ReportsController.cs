using BeautyStudio.Api.Domain;
using BeautyStudio.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BeautyStudio.Api.Controllers;

[ApiController]
[Route("api/reports")]
[Authorize(Roles = RoleNames.Staff)]
public sealed class ReportsController(ReportService service) : ControllerBase
{
    [HttpGet("reservations")]
    public async Task<FileContentResult> Reservations([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken cancellationToken) => File(await service.ReservationReportAsync(from, to, cancellationToken), "application/pdf", $"beautystudio-rezervacije-{from:yyyyMMdd}-{to:yyyyMMdd}.pdf");
    [HttpGet("popular-services")]
    public async Task<FileContentResult> PopularServices([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken cancellationToken) => File(await service.PopularServicesReportAsync(from, to, cancellationToken), "application/pdf", $"beautystudio-usluge-{from:yyyyMMdd}-{to:yyyyMMdd}.pdf");
    // Zajednički zbir (naplate, povrati, neto) za ekran evidencije plaćanja; isti obračun koristi i PDF.
    [HttpGet("payments/summary")]
    public Task<BeautyStudio.Api.Contracts.Payments.PaymentSummaryResponse> PaymentSummary([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken cancellationToken) => service.PaymentSummaryAsync(from, to, cancellationToken);
    [HttpGet("payments")]
    public async Task<FileContentResult> Payments([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken cancellationToken) => File(await service.PaymentReportAsync(from, to, cancellationToken), "application/pdf", $"beautystudio-placanja-{from:yyyyMMdd}-{to:yyyyMMdd}.pdf");
}
