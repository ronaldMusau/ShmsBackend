using System;

namespace ShmsBackend.Api.Helpers;

public static class AgeValidationHelper
{
    public static bool IsAtLeast(DateTime dob, int minAge) => dob.Date <= ShmsBackend.Api.Utilities.Eat.Today.AddYears(-minAge);
}
