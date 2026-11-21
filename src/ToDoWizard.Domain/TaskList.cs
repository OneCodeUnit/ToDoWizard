namespace ToDoWizard.Domain;

public sealed record TaskList
{
    public const int MaxNameLength = 200;
    public const int MaxIconLength = 64;

    public Guid Id { get; }
    public string Name { get; }
    public string Color { get; }
    public string Icon { get; }
    public int Position { get; }

    public TaskList(Guid id, string name, string color, string icon, int position)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentException.ThrowIfNullOrWhiteSpace(color);
        if (color.Length != 7 || color[0] != '#' || !color[1..].All(Uri.IsHexDigit))
        {
            throw new ArgumentException("Use a color in #RRGGBB format.", nameof(color));
        }

        Id = id;
        Name = TaskText.Required(name, MaxNameLength, nameof(name));
        Color = color.ToUpperInvariant();
        Icon = TaskText.Required(icon, MaxIconLength, nameof(icon));
        Position = position;
    }

    public static TaskList Create(string name, string color, string icon, int position) =>
        new(Guid.NewGuid(), name, color, icon, position);

    public TaskList Edit(string name, string color, string icon) => new(Id, name, color, icon, Position);

    public TaskList Reorder(int position) => new(Id, Name, Color, Icon, position);
}
