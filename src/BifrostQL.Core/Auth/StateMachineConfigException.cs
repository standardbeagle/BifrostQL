namespace BifrostQL.Core.Auth;

/// <summary>
/// State-machine metadata <see cref="StateMachineConfigCollector"/> cannot read: the key that is
/// wrong, its value and why, for the model validator's log line.
/// <para><see cref="Exception.Message"/> stays the generic sentence, so a model built without the
/// validator cannot carry configuration to a client through a request that reads it.</para>
/// </summary>
internal sealed class StateMachineConfigException : InvalidOperationException
{
    public StateMachineConfigException(string key, string? value, string reason)
        : base("Invalid state-machine metadata.")
    {
        Key = key;
        Value = value;
        Reason = reason;
    }

    public string Key { get; }

    public string? Value { get; }

    public string Reason { get; }
}
