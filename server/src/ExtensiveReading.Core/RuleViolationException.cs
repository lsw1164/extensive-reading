namespace ExtensiveReading.Core;

/// <summary>A club rule was broken. The message is shown to the person as is.</summary>
public sealed class RuleViolationException(string message) : Exception(message);
