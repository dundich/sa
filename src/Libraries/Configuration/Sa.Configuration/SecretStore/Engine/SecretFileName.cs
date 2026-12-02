namespace Sa.Configuration.SecretStore.Engine;

/// <summary>
/// Validation of the file-name fragments the default chain builds from environment and client
/// names.
/// </summary>
internal static class SecretFileName
{
    /// <summary>Validates a fragment and returns it unchanged.</summary>
    public static string EnsureValid(string value, string kind)
    {
        if (!IsValid(value))
        {
            throw new InvalidOperationException(
                $"Invalid {kind} name '{value}'. Only letters, digits, '-', '_' and '.' are allowed, "
                + "and the name must not be '.' or '..'.");
        }

        return value;
    }

    public static bool IsValid(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or "..")
        {
            return false;
        }

        foreach (char character in value)
        {
            if (!char.IsLetterOrDigit(character) && character is not ('-' or '_' or '.'))
            {
                return false;
            }
        }

        return true;
    }
}
