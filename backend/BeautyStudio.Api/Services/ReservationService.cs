using System.Security.Claims;
using BeautyStudio.Api.Configuration;
using BeautyStudio.Api.Contracts.Reservations;
using BeautyStudio.Api.Data;
using BeautyStudio.Api.Domain;
using BeautyStudio.Api.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace BeautyStudio.Api.Services;

public sealed class ReservationService(BeautyStudioDbContext db, IHttpContextAccessor http, AppConfiguration config, NotificationComposer notifications, PaymentService payments, ILogger<ReservationService> logger) : IReservationService
{
    public async Task<AvailabilityResponse> GetAvailabilityAsync(int serviceId, DateOnly date, CancellationToken ct)
    {
        var service = await db.Services.AsNoTracking().SingleOrDefaultAsync(x => x.Id == serviceId && x.IsActive && x.Category.IsActive, ct) ?? throw new NotFoundException("Usluga nije dostupna.");
        var settings = await db.StudioAbouts.AsNoTracking().SingleAsync(ct);
        var slots = await BuildSlotsAsync(service.DurationMinutes, date, settings, ct);
        return new AvailabilityResponse(slots.Where(x => x.IsAvailable).Select(x => x.StartAtUtc).ToList(), slots);
    }

    // Jedini izvor ponuđenih termina. Koristi ga i prikaz dostupnosti i upis rezervacije (unutar transakcije),
    // pa server prihvata samo početak koji bi bio ponuđen korisniku.
    private async Task<IReadOnlyList<AvailabilitySlot>> BuildSlotsAsync(int durationMinutes, DateOnly date, StudioAbout settings, CancellationToken ct)
    {
        var zone = config.StudioTimeZone;
        DateTime LocalToUtc(int hour) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(date.ToDateTime(new TimeOnly(hour, 0)), DateTimeKind.Unspecified), zone);
        var opening = LocalToUtc(settings.OpeningHour);
        var closing = LocalToUtc(settings.ClosingHour);
        var occupied = await db.Reservations.AsNoTracking().Where(x => x.Status != ReservationStatus.Cancelled && x.StartAtUtc < closing && x.EndAtUtc > opening).Select(x => new { x.StartAtUtc, x.EndAtUtc }).ToListAsync(ct);
        var now = DateTime.UtcNow;
        var horizon = now.AddDays(ReservationRules.MaxDaysAhead);
        bool FitsWorkingHours(DateTime start) => start >= opening && start.AddMinutes(durationMinutes) <= closing;
        AvailabilitySlot Slot(DateTime start)
        {
            if (start <= now) return new AvailabilitySlot(start, false, "Past");
            if (occupied.Any(x => x.StartAtUtc < start.AddMinutes(durationMinutes) && x.EndAtUtc > start)) return new AvailabilitySlot(start, false, "Occupied");
            if (start > horizon) return new AvailabilitySlot(start, false, "OutOfRange");
            return new AvailabilitySlot(start, true, "Available");
        }
        // Puni sati radnog vremena prikazuju se uvijek (slobodni ili onemogućeni).
        var hourly = Enumerable.Range(settings.OpeningHour, Math.Max(0, settings.ClosingHour - settings.OpeningHour)).Select(LocalToUtc).Where(FitsWorkingHours).ToList();
        // Dodatni početak odmah nakon postojeće rezervacije nudi se samo ako je slobodan.
        var afterReservations = occupied.Select(x => DateTime.SpecifyKind(x.EndAtUtc, DateTimeKind.Utc)).Where(FitsWorkingHours).Except(hourly).Select(Slot).Where(x => x.IsAvailable);
        return hourly.Select(Slot).Concat(afterReservations).DistinctBy(x => x.StartAtUtc).OrderBy(x => x.StartAtUtc).ToList();
    }

    public async Task<ReservationResponse> CreateAsync(CreateReservationRequest request, CancellationToken ct)
    {
        if (request.StartAtUtc.Kind != DateTimeKind.Utc) throw new BusinessException("Termin mora biti izražen u UTC vremenu.");
        if (!Enum.IsDefined(request.PaymentMethod)) throw new BusinessException("Način plaćanja nije validan.");
        await using var tx = await BookingLock.BeginAsync(db, ct);
        var service = await db.Services.SingleOrDefaultAsync(x => x.Id == request.ServiceId && x.IsActive && x.Category.IsActive, ct) ?? throw new NotFoundException("Usluga nije dostupna.");
        var user = await db.Users.SingleAsync(x => x.Id == UserId(), ct);
        var settings = await db.StudioAbouts.AsNoTracking().SingleAsync(ct);
        var localStart = TimeZoneInfo.ConvertTimeFromUtc(request.StartAtUtc, config.StudioTimeZone);
        // Isto pravilo kao za prikaz: traženi početak mora pripadati skupu raspoloživih termina tog dana.
        var slots = await BuildSlotsAsync(service.DurationMinutes, DateOnly.FromDateTime(localStart), settings, ct);
        var slot = slots.FirstOrDefault(x => x.StartAtUtc == request.StartAtUtc) ?? throw new BusinessException("Odabrani početak nije među ponuđenim terminima. Odaberite termin iz liste dostupnih termina.");
        if (!slot.IsAvailable)
            throw new BusinessException(slot.Status == "Occupied" ? "Odabrani termin više nije slobodan." : $"Termin mora biti u budućnosti i unutar narednih {ReservationRules.MaxDaysAhead} dana.");
        if (request.PaymentMethod == ReservationPaymentMethod.Card && PaymentService.DepositAmount(service.Price, settings.DepositPercent) <= 0)
            throw new BusinessException(PaymentService.DepositTooLowMessage);
        var end = request.StartAtUtc.AddMinutes(service.DurationMinutes);
        var r = new Reservation { Id = Guid.NewGuid(), UserId = user.Id, ServiceId = service.Id, StartAtUtc = request.StartAtUtc, EndAtUtc = end, PaymentMethod = request.PaymentMethod, TotalAmount = service.Price, DepositPercent = settings.DepositPercent, Currency = config.Currency, CreatedAtUtc = DateTime.UtcNow };
        r.StatusDefinition = await StatusDefinitions.ResolveAsync(db, ReservationStatus.Pending, null, ct);
        r.StatusDefinitionId = r.StatusDefinition.Id;
        db.Reservations.Add(r);
        db.UserActivities.Add(new UserActivity { Id = Guid.NewGuid(), UserId = user.Id, Type = UserActivityType.ServiceReserved, ServiceId = service.Id, CategoryId = service.CategoryId });
        db.ReservationStatusHistories.Add(new ReservationStatusHistory { Id = Guid.NewGuid(), ReservationId = r.Id, ChangedByUserId = user.Id, ToStatus = ReservationStatus.Pending, Reason = "Rezervacija kreirana." });
        var message = request.PaymentMethod == ReservationPaymentMethod.Card
            ? $"Termin za {service.Name}: {localStart:dd.MM.yyyy. HH:mm}. Plaćanje karticom završite u roku od {config.PaymentDeadlineMinutes} minuta, inače se termin oslobađa."
            : $"Termin za {service.Name}: {localStart:dd.MM.yyyy. HH:mm}. Rezervacija čeka potvrdu.";
        await notifications.AddAsync(user.Id, "ReservationCreated", "Rezervacija zaprimljena", message, ct);
        await notifications.StaffAsync("ReservationCreated", "Nova rezervacija", $"{user.FirstName} {user.LastName}: {message}", ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await ClientResponsesAsync([r], ct)).Single();
    }

    public async Task<ClientReservationHistoryResponse> GetClientHistoryAsync(Guid clientId, CancellationToken ct, BeautyStudio.Api.Contracts.Common.ListQuery? query = null)
    {
        RequireStaff();
        var client = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == clientId, ct) ?? throw new NotFoundException("Klijent nije pronađen.");
        query ??= new BeautyStudio.Api.Contracts.Common.ListQuery();
        var source = db.Reservations.Include(x => x.User).Include(x => x.Service).Where(x => x.UserId == clientId);
        if (!string.IsNullOrWhiteSpace(query.Search)) source = source.Where(x => x.Service.Name.Contains(query.Search));
        var page = await BeautyStudio.Api.Contracts.Common.Paging.PageAsync(source.OrderByDescending(x => x.StartAtUtc), query, ct);
        return new ClientReservationHistoryResponse(client.Id, $"{client.FirstName} {client.LastName}", client.Email, await StaffResponsesAsync(page.Items, ct), page.Total, page.Page, page.PageSize);
    }
    public Task<ReservationResponse> CancelMineAsync(Guid id, string reason, CancellationToken ct) => ChangeAsync(id, ReservationStatus.Cancelled, reason, true, ct);
    public Task<ReservationResponse> ChangeStatusAsync(Guid id, ChangeReservationStatusRequest request, CancellationToken ct) { RequireStaff(); return ChangeAsync(id, request.Status, request.Reason, false, ct, request.StatusDefinitionId); }

    private async Task<ReservationResponse> ChangeAsync(Guid id, ReservationStatus target, string reason, bool own, CancellationToken ct, int? definitionId = null)
    {
        reason = InputValidation.Text(reason, "Razlog promjene", 1000);
        var userId = UserId();
        CancellationStripeResult? stripe = null;
        if (target == ReservationStatus.Cancelled)
        {
            // 1) Provjera pod kratkim zaključavanjem (vlasništvo, status, početak tretmana).
            await using (var check = await BookingLock.BeginAsync(db, ct))
            {
                var current = await LoadForChangeAsync(id, ct);
                var problem = ChangeProblem(current, target, own, userId, DateTime.UtcNow);
                if (problem != null) throw problem;
                await StatusDefinitions.ResolveAsync(db, target, definitionId, ct);
                await check.CommitAsync(ct);
            }
            // 2) Stripe (poništavanje sesije / povrat) bez zaključavanja.
            stripe = await payments.PrepareCancellationAsync(id, ct);
            db.ChangeTracker.Clear();
        }

        // 3) Upis pod zaključavanjem uz ponovnu provjeru istih pravila.
        await using var tx = await BookingLock.BeginAsync(db, ct);
        var r = await LoadForChangeAsync(id, ct);
        if (target == ReservationStatus.Cancelled && r != null && (!own || r.UserId == userId)) await payments.ApplyCancellationAsync(r, stripe, ct);
        var latest = ChangeProblem(r, target, own, userId, DateTime.UtcNow);
        if (latest != null)
        {
            // Ako je Stripe već vratio novac, ta činjenica se evidentira iako promjena statusa više nije moguća.
            if (stripe != null) { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
            throw latest;
        }
        var definition = await StatusDefinitions.ResolveAsync(db, target, definitionId, ct);
        if (target == ReservationStatus.Completed) await payments.RecordOnSiteAsync(r!, ct);
        var from = r!.Status;
        r.Status = target;
        r.StatusDefinition = definition;
        r.StatusDefinitionId = definition.Id;
        if (target == ReservationStatus.Cancelled) r.CancellationReason = reason;
        db.ReservationStatusHistories.Add(new ReservationStatusHistory { Id = Guid.NewGuid(), ReservationId = id, ChangedByUserId = userId, FromStatus = from, ToStatus = target, Reason = reason });
        if (own)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.StartAtUtc, DateTimeKind.Utc), config.StudioTimeZone);
            var message = $"{r.User.FirstName} {r.User.LastName} otkazao/la je termin za {r.Service.Name}, {local:dd.MM.yyyy. HH:mm}. Razlog: {reason}";
            await notifications.StaffAsync("ReservationStatusChanged", "Klijent otkazao rezervaciju", message, ct);
        }
        else
        {
            await StatusNotificationAsync(r, reason, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await ClientResponsesAsync([r], ct)).Single();
    }

    private Task<Reservation?> LoadForChangeAsync(Guid id, CancellationToken ct) => db.Reservations.Include(x => x.Service).Include(x => x.User).SingleOrDefaultAsync(x => x.Id == id, ct);

    private static Exception? ChangeProblem(Reservation? r, ReservationStatus target, bool own, Guid userId, DateTime nowUtc)
    {
        if (r == null || own && r.UserId != userId) return new NotFoundException("Rezervacija nije pronađena.");
        if (!ReservationStateMachine.CanTransition(r.Status, target)) return new BusinessException("Ova promjena statusa nije dozvoljena.");
        // Klijent ne može otkazati (niti time tražiti povrat) nakon početka tretmana.
        if (own && !ReservationRules.ClientCanCancel(r, nowUtc)) return new BusinessException("Tretman je već počeo pa termin više nije moguće otkazati niti tražiti povrat sredstava. Obratite se salonu.");
        if (target == ReservationStatus.Completed && r.EndAtUtc > nowUtc) return new BusinessException("Tretman je moguće završiti tek nakon isteka zakazanog trajanja.");
        return null;
    }

    // Oslobađa termine koji nisu potvrđeni na vrijeme:
    //  - kartične rezervacije kojima je istekao rok za plaćanje (nakon provjere stanja uplate kod Stripea),
    //  - ostale rezervacije na čekanju čiji je termin prošao.
    public async Task<int> ProcessExpiredReservationsAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var paymentCutoff = now.AddMinutes(-config.PaymentDeadlineMinutes);
        var candidates = await db.Reservations.AsNoTracking()
            .Where(x => x.Status == ReservationStatus.Pending && (x.EndAtUtc <= now || x.PaymentMethod == ReservationPaymentMethod.Card && (x.CreatedAtUtc <= paymentCutoff || x.StartAtUtc <= now)))
            .Select(x => x.Id).ToListAsync(ct);
        var released = 0;
        foreach (var id in candidates)
        {
            try { if (await ReleaseIfUnpaidAsync(id, ct)) released++; }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogError(e, "Unable to release reservation {ReservationId}.", id); }
        }
        return released;
    }

    private async Task<bool> ReleaseIfUnpaidAsync(Guid id, CancellationToken ct)
    {
        // 2) Provjera stanja uplate kod Stripea (i zatvaranje otvorene sesije) izvan zaključavanja.
        var stripe = await payments.PrepareExpiryAsync(id, ct);
        // 3) Upis pod zaključavanjem uz ponovnu provjeru.
        db.ChangeTracker.Clear();
        await using var tx = await BookingLock.BeginAsync(db, ct);
        var r = await db.Reservations.Include(x => x.Service).SingleAsync(x => x.Id == id, ct);
        var now = DateTime.UtcNow;
        var paymentOverdue = ReservationRules.IsPaymentOverdue(r, config.PaymentDeadlineMinutes, now);
        if (r.Status != ReservationStatus.Pending || !paymentOverdue && r.EndAtUtc > now) return false;
        if (await payments.ApplyExpiryAsync(r, stripe, ct))
        {
            // Uplata je ipak stigla (ili je u toku nova sesija): termin se ne oslobađa.
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return false;
        }
        var cancelledDefinition = await StatusDefinitions.ResolveAsync(db, ReservationStatus.Cancelled, null, ct);
        r.Status = ReservationStatus.Cancelled;
        r.StatusDefinition = cancelledDefinition;
        r.StatusDefinitionId = cancelledDefinition.Id;
        r.CancellationReason = paymentOverdue && r.EndAtUtc > now
            ? $"Kartično plaćanje nije završeno u roku od {config.PaymentDeadlineMinutes} minuta pa je termin oslobođen."
            : "Termin je istekao prije potvrde.";
        db.ReservationStatusHistories.Add(new ReservationStatusHistory { Id = Guid.NewGuid(), ReservationId = r.Id, FromStatus = ReservationStatus.Pending, ToStatus = r.Status, Reason = r.CancellationReason });
        await StatusNotificationAsync(r, r.CancellationReason, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task StatusNotificationAsync(Reservation r, string reason, CancellationToken ct)
    {
        var title = r.Status switch { ReservationStatus.Confirmed => "Rezervacija potvrđena", ReservationStatus.Cancelled => "Rezervacija otkazana", ReservationStatus.Completed => "Tretman završen", _ => "Promjena statusa rezervacije" };
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.StartAtUtc, DateTimeKind.Utc), config.StudioTimeZone);
        var text = $"{r.Service.Name}, {local:dd.MM.yyyy. HH:mm}. {title}. Razlog: {reason}";
        await notifications.AddAsync(r.UserId, "ReservationStatusChanged", title, text, ct);
    }

    public async Task<IReadOnlyList<ReservationResponse>> ClientResponsesAsync(IReadOnlyList<Reservation> rows, CancellationToken ct)
    {
        var ids = rows.Select(x => x.Id).ToList();
        var paid = await db.Payments.AsNoTracking().Include(x => x.Transactions).Where(x => ids.Contains(x.ReservationId)).ToDictionaryAsync(x => x.ReservationId, ct);
        var reviewed = (await db.Reviews.AsNoTracking().Where(x => ids.Contains(x.ReservationId)).Select(x => x.ReservationId).ToListAsync(ct)).ToHashSet();
        var definitions = await db.ReservationStatuses.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var now = DateTime.UtcNow;
        return rows.Select(r => {
            paid.TryGetValue(r.Id, out var p);
            var net = p?.PaidAtUtc != null ? p.Transactions.Sum(x => x.Kind == "Refund" ? -x.Amount : x.Amount) : 0;
            // Pokušaj plaćanja postoji tek kada je kreirana Stripe Checkout sesija.
            var hasAttempt = p != null && (p.Provider != "Stripe" || p.StripeCheckoutSessionId != null);
            DateTime? due = r.PaymentMethod == ReservationPaymentMethod.Card && r.Status == ReservationStatus.Pending && p?.Status != PaymentStatus.Paid ? ReservationRules.PaymentDueAtUtc(r, config.PaymentDeadlineMinutes) : null;
            return new ReservationResponse(r.Id, r.Service.Name, r.StartAtUtc, r.EndAtUtc, r.PaymentMethod, r.Status, r.CancellationReason, p?.Status.ToString() ?? "Unpaid", p?.Status == PaymentStatus.Paid, reviewed.Contains(r.Id), r.TotalAmount, net, Math.Max(0, r.TotalAmount - net), r.Currency, definitions.GetValueOrDefault(r.StatusDefinitionId) ?? r.Status.ToString(), ReservationRules.ClientCanCancel(r, now), hasAttempt, due);
        }).ToList();
    }

    public async Task<IReadOnlyList<StaffReservationResponse>> StaffResponsesAsync(IReadOnlyList<Reservation> rows, CancellationToken ct)
    {
        var ids = rows.Select(x => x.Id).ToList();
        var paid = await db.Payments.AsNoTracking().Where(x => ids.Contains(x.ReservationId)).ToDictionaryAsync(x => x.ReservationId, ct);
        var definitions = await db.ReservationStatuses.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        return rows.Select(r => { paid.TryGetValue(r.Id, out var p); return new StaffReservationResponse(r.Id, r.UserId, $"{r.User.FirstName} {r.User.LastName}", r.User.Email, r.Service.Name, r.StartAtUtc, r.EndAtUtc, r.PaymentMethod, r.Status, r.CancellationReason, p?.Status.ToString() ?? "Unpaid", p?.Amount, p?.Currency, p?.PaidAtUtc, definitions.GetValueOrDefault(r.StatusDefinitionId) ?? r.Status.ToString()); }).ToList();
    }

    private Guid UserId() => Guid.Parse(http.HttpContext!.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private void RequireStaff() { if (!http.HttpContext!.User.IsInRole(RoleNames.Admin) && !http.HttpContext.User.IsInRole(RoleNames.Owner)) throw new UnauthorizedException("Ova akcija zahtijeva vlasničku ili administratorsku ulogu."); }
}
