using BeautyStudio.Api.Domain;

namespace BeautyStudio.Api.Services;

// Pravila koja moraju biti ista na serveru (provjera zahtjeva) i u odgovoru prema aplikaciji (prikaz dugmadi).
public static class ReservationRules
{
    public const int MaxDaysAhead = 90;

    public static readonly ReservationStatus[] ActiveStatuses = [ReservationStatus.Pending, ReservationStatus.Confirmed];
    public static readonly ReservationStatus[] FinishedStatuses = [ReservationStatus.Completed, ReservationStatus.Cancelled];

    // Klijent smije otkazati (i time pokrenuti povrat sredstava) samo aktivnu rezervaciju čiji tretman još nije počeo.
    public static bool ClientCanCancel(Reservation reservation, DateTime nowUtc) =>
        reservation.Status is ReservationStatus.Pending or ReservationStatus.Confirmed && reservation.StartAtUtc > nowUtc;

    // Rok za kartično plaćanje: X minuta od kreiranja, ali najkasnije početak termina.
    public static DateTime PaymentDueAtUtc(Reservation reservation, int deadlineMinutes)
    {
        var due = reservation.CreatedAtUtc.AddMinutes(deadlineMinutes);
        return DateTime.SpecifyKind(due < reservation.StartAtUtc ? due : reservation.StartAtUtc, DateTimeKind.Utc);
    }

    public static bool IsPaymentOverdue(Reservation reservation, int deadlineMinutes, DateTime nowUtc) =>
        reservation.PaymentMethod == ReservationPaymentMethod.Card && reservation.Status == ReservationStatus.Pending && PaymentDueAtUtc(reservation, deadlineMinutes) <= nowUtc;

    public static ReservationStatus[]? StatusGroup(string? group) => group?.Trim().ToLowerInvariant() switch
    {
        null or "" or "all" => null,
        "active" => ActiveStatuses,
        "finished" => FinishedStatuses,
        _ => throw new Exceptions.BusinessException("Grupa statusa nije validna. Dozvoljeno: active ili finished."),
    };
}
