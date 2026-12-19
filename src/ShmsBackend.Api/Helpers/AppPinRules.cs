namespace ShmsBackend.Api.Helpers;

/// <summary>
/// What a phone-app lock PIN may be: exactly 4 digits, not one digit repeated (0000) and not a straight run up or down
/// (1234, 9876, 0123). Those are the first guesses anyone holding the phone would try.
/// </summary>
public static class AppPinRules
{
    public const int Length = 4;
    /// <summary>Wrong PINs in a row before that device is signed out.</summary>
    public const int MaxWrongTries = 3;

    /// <returns>null when the PIN is allowed, otherwise the reason in plain words.</returns>
    public static string? Problem(string? pin)
    {
        if (string.IsNullOrEmpty(pin) || pin.Length != Length || !pin.All(char.IsAsciiDigit))
            return "The PIN must be exactly 4 digits.";
        if (pin.Distinct().Count() == 1)
            return "Choose a PIN that is not one digit repeated.";
        bool up = true, down = true;
        for (var i = 1; i < pin.Length; i++)
        {
            if (pin[i] - pin[i - 1] != 1) up = false;
            if (pin[i] - pin[i - 1] != -1) down = false;
        }
        if (up || down) return "Choose a PIN that is not a run of digits like 1234.";
        return null;
    }
}
