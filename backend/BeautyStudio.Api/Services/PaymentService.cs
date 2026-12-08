using System.Security.Claims;
using BeautyStudio.Api.Configuration;
using BeautyStudio.Api.Contracts.Payments;
using BeautyStudio.Api.Data;
using BeautyStudio.Api.Domain;
using BeautyStudio.Api.Exceptions;
using Microsoft.EntityFrameworkCore;
using Stripe;
using Stripe.Checkout;

namespace BeautyStudio.Api.Services;

// Rezultat Stripe Checkout sesije pročitan izvan zaključavanja (uključujući URL potvrde ako je plaćeno).
public sealed record StripeSessionResult(Session Session, string? ReceiptUrl);

// Rezultat Stripe poziva koji su potrebni za otkazivanje: stanje sesije i eventualni povrat sredstava.
public sealed record CancellationStripeResult(StripeSessionResult? Session, Refund? Refund);

// Svaka operacija koja zove Stripe radi u tri koraka:
//   1) provjera i priprema  – kratko BookingLock zaključavanje (ili samo čitanje),
//   2) Stripe poziv         – bez zaključavanja i bez otvorene transakcije,
//   3) upis rezultata       – ponovo BookingLock, ponovna provjera stanja i upis.
// Tako zajedničko zaključavanje (otkazivanje, registracija, šifarnici) nikada ne čeka mrežni odgovor Stripea.
public sealed class PaymentService(BeautyStudioDbContext db, IHttpContextAccessor http, AppConfiguration config, NotificationComposer notifications, ILogger<PaymentService> logger)
{
    public const string DepositTooLowMessage = "Iznos avansa nakon zaokruživanja iznosi 0,00 i nije ga moguće naplatiti karticom. Odaberite plaćanje na mjestu ili kontaktirajte salon.";
    public const string NotStartedStatus = "NotStarted";

    private Guid UserId() => Guid.Parse(http.HttpContext!.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private StripeClient Client()
    {
        if (string.IsNullOrWhiteSpace(config.StripeSecretKey) || !config.StripeSecretKey.StartsWith("sk_test_"))
            throw new BusinessException("Stripe sandbox nije konfigurisan. Administrator treba postaviti STRIPE_SECRET_KEY test ključ.");
        return new StripeClient(config.StripeSecretKey);
    }

    // Iznos koji se šalje Stripeu (puni iznos ili avans), zaokružen na dvije decimale.
    public static decimal DepositAmount(decimal total, int depositPercent) => decimal.Round(total * depositPercent / 100m, 2, MidpointRounding.AwayFromZero);
    private static long Cents(decimal amount) => (long)(amount * 100);

    public async Task<CheckoutResponse> CheckoutAsync(Guid reservationId, CancellationToken ct, bool mobile = false)
    {
        var userId = UserId();
        // 1) Provjera i priprema pod zaključavanjem.
        decimal amount; string currency, productName; string? previousSessionId;
        await using (var check = await BookingLock.BeginAsync(db, ct))
        {
            var r = await db.Reservations.AsNoTracking().Include(x => x.Service).SingleOrDefaultAsync(x => x.Id == reservationId && x.UserId == userId, ct) ?? throw new NotFoundException("Rezervacija nije pronađena.");
            var p = await db.Payments.AsNoTracking().SingleOrDefaultAsync(x => x.ReservationId == r.Id, ct);
            var problem = CheckoutProblem(r, p, DateTime.UtcNow);
            if (problem != null) throw new BusinessException(problem);
            amount = DepositAmount(r.TotalAmount, r.DepositPercent);
            // Provjera nakon zaokruživanja, prije bilo kakvog poziva Stripeu.
            if (amount <= 0) throw new BusinessException(DepositTooLowMessage);
            currency = r.Currency;
            productName = r.Service.Name + (r.DepositPercent < 100 ? $" — avans {r.DepositPercent}%" : "");
            previousSessionId = p?.StripeCheckoutSessionId;
            await check.CommitAsync(ct);
        }

        // 2) Stripe pozivi bez zaključavanja.
        var sessions = new SessionService(Client());
        if (previousSessionId != null)
        {
            var existing = await FetchSessionAsync(previousSessionId, false, ct);
            if (existing.Session.PaymentStatus == "paid")
            {
                await RecordSessionAsync(reservationId, existing, ct);
                throw new BusinessException("Plaćanje je već evidentirano. Osvježite rezervacije.");
            }
            if (existing.Session.Status == "open") return new CheckoutResponse(existing.Session.Url, PaymentStatus.Pending.ToString());
        }
        var url = (mobile ? config.PaymentMobileReturnBaseUrl : config.PaymentReturnBaseUrl).TrimEnd('/') + "/api/payments/return?reservationId=" + reservationId;
        var created = await StripeAsync(() => sessions.CreateAsync(new SessionCreateOptions
        {
            Mode = "payment", SuccessUrl = url + "&result=success", CancelUrl = url + "&result=cancel",
            ClientReferenceId = reservationId.ToString(), Metadata = new() { ["reservationId"] = reservationId.ToString() },
            LineItems = [new SessionLineItemOptions { Quantity = 1, PriceData = new SessionLineItemPriceDataOptions { Currency = currency, UnitAmount = Cents(amount), ProductData = new SessionLineItemPriceDataProductDataOptions { Name = productName } } }],
        }, new RequestOptions { IdempotencyKey = $"checkout-{reservationId}-{previousSessionId ?? "initial"}" }, ct), "Stripe trenutno ne može pokrenuti plaćanje. Pokušajte ponovo.", reservationId);

        // 3) Upis rezultata pod zaključavanjem, uz ponovnu provjeru stanja rezervacije.
        string? lateProblem;
        db.ChangeTracker.Clear();
        await using (var write = await BookingLock.BeginAsync(db, ct))
        {
            var r = await db.Reservations.SingleAsync(x => x.Id == reservationId, ct);
            var p = await db.Payments.SingleOrDefaultAsync(x => x.ReservationId == reservationId, ct);
            lateProblem = CheckoutProblem(r, p, DateTime.UtcNow);
            if (lateProblem == null && p?.StripeCheckoutSessionId != previousSessionId && p?.StripeCheckoutSessionId != created.Id)
                lateProblem = "Plaćanje je u međuvremenu pokrenuto iz drugog zahtjeva. Osvježite rezervacije.";
            if (lateProblem == null)
            {
                if (p == null) { p = new Payment { Id = Guid.NewGuid(), ReservationId = reservationId }; db.Payments.Add(p); }
                p.Provider = "Stripe";
                p.Amount = amount;
                p.Currency = currency;
                p.StripeCheckoutSessionId = created.Id;
                p.StripePaymentIntentId = null;
                p.Status = PaymentStatus.Pending;
                await db.SaveChangesAsync(ct);
                await write.CommitAsync(ct);
                return new CheckoutResponse(created.Url, p.Status.ToString());
            }
        }
        // Rezervacija je u međuvremenu otkazana ili istekla: poništavamo upravo kreiranu sesiju (izvan zaključavanja).
        await TryExpireAsync(created.Id, ct);
        throw new BusinessException(lateProblem);
    }

    private string? CheckoutProblem(Reservation r, Payment? p, DateTime now)
    {
        if (r.PaymentMethod != ReservationPaymentMethod.Card || r.Status is ReservationStatus.Cancelled or ReservationStatus.Completed || r.EndAtUtc <= now)
            return "Kartično plaćanje je dostupno samo za aktivne buduće rezervacije.";
        if (ReservationRules.IsPaymentOverdue(r, config.PaymentDeadlineMinutes, now))
            return "Rok za plaćanje je istekao pa se termin oslobađa. Rezervišite novi termin.";
        if (p?.Status is PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.RefundPending or PaymentStatus.PartiallyRefunded)
            return "Ova rezervacija je već plaćena ili je u toku povrat sredstava.";
        return null;
    }

    public async Task<PaymentResponse> VerifyAsync(Guid reservationId, CancellationToken ct)
    {
        var userId = UserId();
        // 1) Provjera (samo čitanje).
        var r = await db.Reservations.AsNoTracking().Include(x => x.Service).Include(x => x.User).SingleOrDefaultAsync(x => x.Id == reservationId && x.UserId == userId, ct) ?? throw new NotFoundException("Rezervacija nije pronađena.");
        var p = await db.Payments.AsNoTracking().SingleOrDefaultAsync(x => x.ReservationId == reservationId, ct);
        // Plaćanje nije ni pokrenuto: vraćamo status koji aplikacija prikazuje porukom umjesto greške.
        if (p == null || p.Provider == "Stripe" && p.StripeCheckoutSessionId == null)
            return new PaymentResponse(p?.Id ?? Guid.Empty, r.Id, r.User.FirstName + " " + r.User.LastName, r.Service.Name, r.StartAtUtc, DepositAmount(r.TotalAmount, r.DepositPercent), r.Currency, NotStartedStatus, p?.CreatedAtUtc ?? DateTime.UtcNow, null, "Stripe", 0, null, null, r.TotalAmount);

        // 2) Stripe pozivi bez zaključavanja.
        StripeSessionResult? session = null;
        Refund? refund = null;
        if (p.Provider == "Stripe" && p.Status is PaymentStatus.Pending or PaymentStatus.Expired or PaymentStatus.Failed)
            session = await FetchSessionAsync(p.StripeCheckoutSessionId!, false, ct);
        if (p.Status == PaymentStatus.RefundPending && p.StripeRefundId != null)
            refund = await StripeAsync(() => new RefundService(Client()).GetAsync(p.StripeRefundId, cancellationToken: ct), "Stanje povrata trenutno nije moguće provjeriti. Pokušajte ponovo.", reservationId);

        // 3) Upis rezultata.
        if (session != null || refund != null)
        {
            bool needsRefund;
            db.ChangeTracker.Clear();
            await using (var write = await BookingLock.BeginAsync(db, ct))
            {
                var tracked = await LoadAsync(reservationId, ct);
                if (session != null) await ApplySessionAsync(tracked, session, ct);
                if (refund != null) await ApplyRefundAsync(tracked, refund, ct);
                needsRefund = NeedsRefundAfterCancellation(tracked);
                await db.SaveChangesAsync(ct);
                await write.CommitAsync(ct);
            }
            if (needsRefund) await RefundCancelledReservationAsync(reservationId, ct);
        }
        return await ResponseAsync(reservationId, ct);
    }

    // Korak 2 otkazivanja (bez zaključavanja): poništava otvorenu sesiju i traži povrat ako je rezervacija plaćena.
    public async Task<CancellationStripeResult?> PrepareCancellationAsync(Guid reservationId, CancellationToken ct)
    {
        var p = await db.Payments.AsNoTracking().SingleOrDefaultAsync(x => x.ReservationId == reservationId, ct);
        if (p == null || p.Status == PaymentStatus.Refunded) return null;
        StripeSessionResult? session = null;
        var paid = p.Status is PaymentStatus.Paid or PaymentStatus.RefundPending or PaymentStatus.PartiallyRefunded;
        var paymentIntentId = p.StripePaymentIntentId;
        if (p.Provider == "Stripe" && p.Status == PaymentStatus.Pending && p.StripeCheckoutSessionId != null)
        {
            session = await FetchSessionAsync(p.StripeCheckoutSessionId, true, ct);
            if (session.Session.PaymentStatus == "paid") { paid = true; paymentIntentId = session.Session.PaymentIntentId; }
        }
        var refund = paid ? await CreateOrFetchRefundAsync(p, paymentIntentId, ct) : null;
        return new CancellationStripeResult(session, refund);
    }

    // Korak 3 otkazivanja (pod zaključavanjem): upisuje rezultate Stripe poziva i provjerava da nije ostao nevraćen iznos.
    public async Task ApplyCancellationAsync(Reservation r, CancellationStripeResult? result, CancellationToken ct)
    {
        var p = await db.Payments.Include(x => x.Reservation).ThenInclude(x => x.Service).SingleOrDefaultAsync(x => x.ReservationId == r.Id, ct);
        if (p == null) return;
        if (result?.Session != null) await ApplySessionAsync(p, result.Session, ct);
        if (result?.Refund != null) await ApplyRefundAsync(p, result.Refund, ct);
        if (p.Status is PaymentStatus.Paid or PaymentStatus.PartiallyRefunded || p.Status == PaymentStatus.Pending && p.StripeCheckoutSessionId != result?.Session?.Session.Id && p.StripeCheckoutSessionId != null)
            throw new BusinessException("Stanje plaćanja se promijenilo tokom otkazivanja. Pokušajte ponovo.");
    }

    // Korak 2 za istek roka plaćanja (bez zaključavanja): provjerava stanje uplate i zatvara otvorenu sesiju.
    public async Task<StripeSessionResult?> PrepareExpiryAsync(Guid reservationId, CancellationToken ct)
    {
        var p = await db.Payments.AsNoTracking().SingleOrDefaultAsync(x => x.ReservationId == reservationId, ct);
        if (p == null || p.Provider != "Stripe" || p.Status != PaymentStatus.Pending || p.StripeCheckoutSessionId == null) return null;
        return await FetchSessionAsync(p.StripeCheckoutSessionId, true, ct);
    }

    // Korak 3 za istek roka plaćanja (pod zaključavanjem). Vraća true ako je uplata ipak evidentirana.
    public async Task<bool> ApplyExpiryAsync(Reservation r, StripeSessionResult? result, CancellationToken ct)
    {
        var p = await db.Payments.Include(x => x.Reservation).ThenInclude(x => x.Service).SingleOrDefaultAsync(x => x.ReservationId == r.Id, ct);
        if (p == null) return false;
        if (result != null) await ApplySessionAsync(p, result, ct);
        if (p.Status is PaymentStatus.Paid or PaymentStatus.RefundPending or PaymentStatus.Refunded or PaymentStatus.PartiallyRefunded) return true;
        // Sesija je u međuvremenu zamijenjena novom koju nismo provjerili – ne oslobađamo termin u ovom krugu.
        if (p.Status == PaymentStatus.Pending && p.StripeCheckoutSessionId != null && p.StripeCheckoutSessionId != result?.Session.Id) return true;
        if (p.Status == PaymentStatus.Pending) p.Status = PaymentStatus.Expired;
        return false;
    }

    private async Task<StripeSessionResult> FetchSessionAsync(string sessionId, bool expireIfOpen, CancellationToken ct)
    {
        var service = new SessionService(Client());
        var session = await StripeAsync(() => service.GetAsync(sessionId, cancellationToken: ct), "Stanje plaćanja trenutno nije moguće provjeriti. Pokušajte ponovo.", null);
        if (expireIfOpen && session.Status == "open")
        {
            try { session = await service.ExpireAsync(session.Id, cancellationToken: ct); }
            catch (StripeException) { session = await StripeAsync(() => service.GetAsync(sessionId, cancellationToken: ct), "Stanje plaćanja trenutno nije moguće provjeriti. Pokušajte ponovo.", null); }
        }
        return await WithReceiptAsync(session, ct);
    }

    private async Task<StripeSessionResult> WithReceiptAsync(Session session, CancellationToken ct)
    {
        if (session.PaymentStatus != "paid" || session.PaymentIntentId == null) return new StripeSessionResult(session, null);
        try
        {
            var intent = await new PaymentIntentService(Client()).GetAsync(session.PaymentIntentId, new PaymentIntentGetOptions { Expand = ["latest_charge"] }, cancellationToken: ct);
            return new StripeSessionResult(session, intent.LatestCharge?.ReceiptUrl);
        }
        catch (StripeException e)
        {
            // Potvrda (receipt) nije presudna za evidenciju uplate.
            logger.LogWarning(e, "Stripe receipt lookup failed for session {SessionId}.", session.Id);
            return new StripeSessionResult(session, null);
        }
    }

    private async Task TryExpireAsync(string sessionId, CancellationToken ct)
    {
        try { await new SessionService(Client()).ExpireAsync(sessionId, cancellationToken: ct); }
        catch (StripeException e) { logger.LogWarning(e, "Stripe session {SessionId} could not be expired.", sessionId); }
    }

    private async Task<Refund> CreateOrFetchRefundAsync(Payment p, string? paymentIntentId, CancellationToken ct)
    {
        if (p.Provider != "Stripe" || paymentIntentId == null) throw new BusinessException("Povrat ovog plaćanja nije dostupan preko Stripea.");
        var service = new RefundService(Client());
        var remaining = p.Amount - p.RefundedAmount;
        return await StripeAsync(() => p.StripeRefundId == null || p.Status == PaymentStatus.PartiallyRefunded
            ? service.CreateAsync(new RefundCreateOptions { PaymentIntent = paymentIntentId, Amount = Cents(remaining), Reason = "requested_by_customer", Metadata = new() { ["reservationId"] = p.ReservationId.ToString() } }, new RequestOptions { IdempotencyKey = "refund-" + p.Id + "-" + Cents(remaining) }, ct)
            : service.GetAsync(p.StripeRefundId, cancellationToken: ct), "Povrat sredstava nije potvrđen. Rezervacija ostaje aktivna; pokušajte ponovo.", p.ReservationId);
    }

    // Uplata je stigla nakon otkazivanja: Stripe povrat izvan zaključavanja, upis rezultata pod zaključavanjem.
    private async Task RefundCancelledReservationAsync(Guid reservationId, CancellationToken ct)
    {
        var p = await db.Payments.AsNoTracking().Include(x => x.Reservation).SingleAsync(x => x.ReservationId == reservationId, ct);
        if (!NeedsRefundAfterCancellation(p)) return;
        var refund = await CreateOrFetchRefundAsync(p, p.StripePaymentIntentId, ct);
        db.ChangeTracker.Clear();
        await using var write = await BookingLock.BeginAsync(db, ct);
        var tracked = await LoadAsync(reservationId, ct);
        await ApplyRefundAsync(tracked, refund, ct);
        await db.SaveChangesAsync(ct);
        await write.CommitAsync(ct);
    }

    private static bool NeedsRefundAfterCancellation(Payment p) =>
        p.Reservation.Status == ReservationStatus.Cancelled && p.Provider == "Stripe" && p.Status is PaymentStatus.Paid or PaymentStatus.PartiallyRefunded;

    private async Task ApplyRefundAsync(Payment p, Refund refund, CancellationToken ct)
    {
        if (p.Status == PaymentStatus.Refunded) return;
        if (refund.Status == "failed" || refund.Status == "canceled") throw new BusinessException("Stripe nije odobrio povrat. Kontaktirajte salon.");
        p.StripeRefundId = refund.Id;
        if (refund.Status != "succeeded") { p.Status = PaymentStatus.RefundPending; return; }
        if (await db.PaymentTransactions.AnyAsync(x => x.ProviderId == refund.Id, ct)) return;
        p.RefundedAmount += refund.Amount / 100m;
        p.Status = p.RefundedAmount >= p.Amount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        p.RefundedAtUtc = DateTime.UtcNow;
        db.PaymentTransactions.Add(new PaymentTransaction { Id = Guid.NewGuid(), PaymentId = p.Id, Kind = "Refund", ProviderId = refund.Id, Amount = refund.Amount / 100m });
        await notifications.AddAsync(p.Reservation.UserId, "PaymentRefunded", "Povrat sredstava potvrđen", $"Za {p.Reservation.Service.Name} vraćeno je {p.RefundedAmount:0.00} {p.Currency.ToUpperInvariant()}.", ct);
        await notifications.StaffAsync("PaymentRefunded", "Povrat sredstava", $"Povrat za rezervaciju {p.Reservation.Service.Name}: {p.RefundedAmount:0.00} {p.Currency.ToUpperInvariant()}.", ct);
    }

    // Upis stanja Stripe sesije (bez mrežnih poziva – svi podaci su pročitani prije zaključavanja).
    private async Task ApplySessionAsync(Payment p, StripeSessionResult result, CancellationToken ct)
    {
        var session = result.Session;
        if (p.StripeCheckoutSessionId != session.Id) return;
        if (p.Status is PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.RefundPending or PaymentStatus.PartiallyRefunded) return;
        if (session.PaymentStatus == "paid")
        {
            if (session.ClientReferenceId != p.ReservationId.ToString() || session.Currency != p.Currency || session.AmountTotal != Cents(p.Amount))
                throw new BusinessException("Podaci Stripe transakcije ne odgovaraju rezervaciji.");
            p.Status = PaymentStatus.Paid;
            p.StripePaymentIntentId = session.PaymentIntentId;
            p.PaidAtUtc = DateTime.UtcNow;
            p.ReceiptUrl = result.ReceiptUrl ?? p.ReceiptUrl;
            if (!await db.PaymentTransactions.AnyAsync(x => x.ProviderId == session.PaymentIntentId, ct))
                db.PaymentTransactions.Add(new PaymentTransaction { Id = Guid.NewGuid(), PaymentId = p.Id, Kind = "Charge", ProviderId = session.PaymentIntentId, Amount = p.Amount });
            if (p.Reservation.Status == ReservationStatus.Pending)
            {
                p.Reservation.Status = ReservationStatus.Confirmed;
                p.Reservation.StatusDefinition = await StatusDefinitions.ResolveAsync(db, ReservationStatus.Confirmed, null, ct);
                p.Reservation.StatusDefinitionId = p.Reservation.StatusDefinition.Id;
                db.ReservationStatusHistories.Add(new ReservationStatusHistory { Id = Guid.NewGuid(), ReservationId = p.ReservationId, FromStatus = ReservationStatus.Pending, ToStatus = ReservationStatus.Confirmed, Reason = "Rezervacija automatski potvrđena nakon Stripe plaćanja." });
                await notifications.AddAsync(p.Reservation.UserId, "ReservationStatusChanged", "Rezervacija potvrđena", $"Termin za {p.Reservation.Service.Name} potvrđen je nakon plaćanja.", ct);
            }
            await notifications.AddAsync(p.Reservation.UserId, "PaymentReceived", "Plaćanje potvrđeno", $"Plaćanje za {p.Reservation.Service.Name}: {p.Amount:0.00} {p.Currency.ToUpperInvariant()}.", ct);
            await notifications.StaffAsync("PaymentReceived", "Novo plaćanje", $"Plaćanje rezervacije {p.Reservation.Service.Name}: {p.Amount:0.00} {p.Currency.ToUpperInvariant()}.", ct);
        }
        else if (session.Status == "expired") p.Status = PaymentStatus.Expired;
    }

    // Upis rezultata sesije (korak 3) i, ako je uplata stigla za otkazanu rezervaciju, povrat sredstava.
    private async Task RecordSessionAsync(Guid reservationId, StripeSessionResult result, CancellationToken ct)
    {
        bool needsRefund;
        db.ChangeTracker.Clear();
        await using (var write = await BookingLock.BeginAsync(db, ct))
        {
            var p = await LoadAsync(reservationId, ct);
            await ApplySessionAsync(p, result, ct);
            needsRefund = NeedsRefundAfterCancellation(p);
            await db.SaveChangesAsync(ct);
            await write.CommitAsync(ct);
        }
        if (needsRefund) await RefundCancelledReservationAsync(reservationId, ct);
    }

    public async Task RecordOnSiteAsync(Reservation r, CancellationToken ct)
    {
        var p = await db.Payments.SingleOrDefaultAsync(x => x.ReservationId == r.Id, ct);
        if (r.PaymentMethod == ReservationPaymentMethod.Card && p?.Status != PaymentStatus.Paid)
            throw new BusinessException("Kartično plaćanje mora biti potvrđeno prije završavanja tretmana.");
        if (p == null) { p = new Payment { Id = Guid.NewGuid(), ReservationId = r.Id, Amount = r.TotalAmount, Currency = r.Currency, Provider = "OnSite", Status = PaymentStatus.Paid, PaidAtUtc = DateTime.UtcNow }; db.Payments.Add(p); }
        var due = r.PaymentMethod == ReservationPaymentMethod.Card ? r.TotalAmount - p.Amount : p.Amount;
        if (due > 0)
        {
            var reference = "onsite-" + r.Id;
            if (!await db.PaymentTransactions.AnyAsync(x => x.ProviderId == reference, ct))
                db.PaymentTransactions.Add(new PaymentTransaction { Id = Guid.NewGuid(), PaymentId = p.Id, Kind = r.PaymentMethod == ReservationPaymentMethod.Card ? "OnSiteCharge" : "Charge", ProviderId = reference, Amount = due });
            await notifications.AddAsync(r.UserId, "PaymentReceived", "Plaćanje na mjestu evidentirano", $"Za {r.Service.Name} evidentirana je naplata na mjestu: {due:0.00} {r.Currency.ToUpperInvariant()}.", ct);
        }
    }

    public async Task HandleWebhookAsync(string json, string signature, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.StripeWebhookSecret)) throw new BusinessException("Stripe webhook nije konfigurisan.");
        Event stripeEvent;
        try { stripeEvent = EventUtility.ConstructEvent(json, signature, config.StripeWebhookSecret); }
        catch (StripeException) { throw new BusinessException("Stripe potpis poruke nije validan."); }
        if (stripeEvent.Data.Object is Session session)
        {
            var reservationId = await db.Payments.AsNoTracking().Where(x => x.StripeCheckoutSessionId == session.Id).Select(x => (Guid?)x.ReservationId).SingleOrDefaultAsync(ct);
            if (reservationId == null) return;
            if (stripeEvent.Type is "checkout.session.completed" or "checkout.session.async_payment_succeeded" or "checkout.session.expired")
            {
                var result = await WithReceiptAsync(session, ct); // Stripe poziv prije zaključavanja
                await RecordSessionAsync(reservationId.Value, result, ct);
            }
            else if (stripeEvent.Type == "checkout.session.async_payment_failed")
            {
                await using var write = await BookingLock.BeginAsync(db, ct);
                var p = await LoadAsync(reservationId.Value, ct);
                if (p.Status == PaymentStatus.Pending && p.StripeCheckoutSessionId == session.Id) p.Status = PaymentStatus.Failed;
                await db.SaveChangesAsync(ct);
                await write.CommitAsync(ct);
            }
        }
        else if (stripeEvent.Data.Object is Refund refund)
        {
            await using var write = await BookingLock.BeginAsync(db, ct);
            var p = await db.Payments.Include(x => x.Reservation).ThenInclude(x => x.Service).SingleOrDefaultAsync(x => x.StripePaymentIntentId == refund.PaymentIntentId, ct);
            if (p != null) await ApplyRefundAsync(p, refund, ct);
            await db.SaveChangesAsync(ct);
            await write.CommitAsync(ct);
        }
    }

    private async Task<T> StripeAsync<T>(Func<Task<T>> call, string message, Guid? reservationId)
    {
        try { return await call(); }
        catch (StripeException e) { logger.LogError(e, "Stripe request failed for reservation {ReservationId}.", reservationId); throw new BusinessException(message); }
    }

    private async Task<Payment> LoadAsync(Guid id, CancellationToken ct) => await db.Payments.Include(x => x.Reservation).ThenInclude(x => x.Service).SingleOrDefaultAsync(x => x.ReservationId == id, ct) ?? throw new NotFoundException("Evidencija plaćanja nije pronađena.");
    public Task<PaymentResponse> ResponseAsync(Guid id, CancellationToken ct) => db.Payments.AsNoTracking().Where(x => x.ReservationId == id).Select(PaymentProjection.Response).SingleAsync(ct);
}
