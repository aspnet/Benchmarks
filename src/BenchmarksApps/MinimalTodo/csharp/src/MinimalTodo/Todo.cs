namespace MinimalTodo;

public sealed record Todo(int Id, string Title, DateOnly? DueBy, bool IsComplete);
