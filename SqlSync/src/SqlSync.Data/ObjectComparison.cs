namespace SqlSync.Data;

// How one object on the primary compares with the secondary. Status is InSync, Missing or Differs.
public record ObjectComparison<T>(T Item, string Status, string Detail);
