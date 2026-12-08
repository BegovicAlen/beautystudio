namespace BeautyStudio.Api.Contracts.Reservations;

// Slots sadrži sve ponuđene početke za dan; zauzeti i prošli termini imaju IsAvailable = false.
// AvailableStartAtUtc ostaje radi kompatibilnosti i sadrži samo slobodne početke.
public sealed record AvailabilityResponse(IReadOnlyList<DateTime> AvailableStartAtUtc, IReadOnlyList<AvailabilitySlot> Slots);

// Status: Available (slobodan), Occupied (zauzet), Past (prošao), OutOfRange (izvan perioda rezervacije).
public sealed record AvailabilitySlot(DateTime StartAtUtc, bool IsAvailable, string Status);
