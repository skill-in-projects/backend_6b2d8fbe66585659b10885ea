namespace Backend.Models;

public record Loaf(int Id, int Number, bool Reserved);

public record Reservation(int LoafId, int LoafNumber, string CustomerName, DateTime ReservedAt);

public record ReserveRequest(int LoafId, string? Name);

public record NameRequest(string? Name);
