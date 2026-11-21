namespace ToDoWizard.Domain;

internal static class TaskText
{
    public static string Required(string value, int maxLength, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        return Bounded(value.Trim(), maxLength, parameterName);
    }

    public static string Bounded(string value, int maxLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Length > maxLength)
        {
            throw new ArgumentException($"Use at most {maxLength} characters.", parameterName);
        }

        return value;
    }
}
