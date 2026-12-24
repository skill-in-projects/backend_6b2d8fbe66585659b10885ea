namespace Backend.Models;

public record Loaf(int Id, int Number, bool Reserved);

public record Reservation(int LoafId, int LoafNumber, string CustomerName, DateTime ReservedAt);

public record ReserveRequest(int LoafId, string? Name);

public record NameRequest(string? Name);

public record RaceAnswer(string Buyer, string Result);

public record RaceReservation(string CustomerName, DateTime ReservedAt);

public record RaceResult(List<RaceAnswer> Answers, List<RaceReservation> Reservations, int LoavesLeft);
