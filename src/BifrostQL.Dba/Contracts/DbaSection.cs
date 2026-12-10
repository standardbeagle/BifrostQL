using System.Text.Json.Serialization;

namespace BifrostQL.Dba.Contracts;

/// <summary>Whether a <see cref="DbaSection{T}"/> carries its data, some of it, or none.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DbaStatus>))]
public enum DbaStatus
{
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("partial")] Partial,
    [JsonStringEnumMemberName("unavailable")] Unavailable,
}

/// <summary>Why a section (or part of one) is missing. The frontend shows the sentence; it never branches on the code.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DbaReasonCode>))]
public enum DbaReasonCode
{
    [JsonStringEnumMemberName("permission")] Permission,
    [JsonStringEnumMemberName("extensionMissing")] ExtensionMissing,
    [JsonStringEnumMemberName("featureOff")] FeatureOff,
    [JsonStringEnumMemberName("version")] Version,
    [JsonStringEnumMemberName("notApplicable")] NotApplicable,
    [JsonStringEnumMemberName("buildOption")] BuildOption,
    [JsonStringEnumMemberName("timeout")] Timeout,
    [JsonStringEnumMemberName("notImplemented")] NotImplemented,
    [JsonStringEnumMemberName("readOnly")] ReadOnly,
}

/// <summary>
/// A missing permission, extension, feature or version, as data rather than an exception
/// (spec 3.2). <paramref name="Remedy"/> is a template with a placeholder such as
/// <c>&lt;your login&gt;</c>; the login name is never interpolated.
/// </summary>
public sealed record DbaUnavailable(DbaReasonCode Code, string Sentence, string? Remedy, string? Feature)
{
    /// <summary>The sentence every stub returns until its slice lands.</summary>
    public const string NotImplementedSentence = "This view is not implemented yet for this database engine.";

    /// <summary>The "not implemented yet" shape every stub engine x feature pair returns.</summary>
    public static DbaUnavailable NotImplemented(string feature) =>
        new(DbaReasonCode.NotImplemented, NotImplementedSentence, null, feature);

    /// <summary>A feature that does not exist on this engine (an explanation, not an error).</summary>
    public static DbaUnavailable NotApplicable(string feature, string sentence) =>
        new(DbaReasonCode.NotApplicable, sentence, null, feature);
}

/// <summary>
/// One section of a DBA response: <see cref="DbaStatus.Ok"/> with data,
/// <see cref="DbaStatus.Partial"/> with data and what is missing, or
/// <see cref="DbaStatus.Unavailable"/> with the reason. One missing permission greys one
/// section, never the whole pane.
/// </summary>
public sealed record DbaSection<T>(DbaStatus Status, T? Data, DbaUnavailable? Unavailable, IReadOnlyList<DbaUnavailable> Partial)
{
    public static DbaSection<T> Ok(T data) => new(DbaStatus.Ok, data, null, []);

    public static DbaSection<T> PartialOf(T data, IReadOnlyList<DbaUnavailable> missing) =>
        missing.Count == 0 ? Ok(data) : new(DbaStatus.Partial, data, null, missing);

    public static DbaSection<T> Missing(DbaUnavailable why) => new(DbaStatus.Unavailable, default, why, []);

    public static DbaSection<T> NotImplemented(string feature) => Missing(DbaUnavailable.NotImplemented(feature));
}

/// <summary>Sections that carry no data, only a status (capabilities, server capture).</summary>
public static class DbaFlag
{
    public static DbaSection<object> Ok() => new(DbaStatus.Ok, null, null, []);
    public static DbaSection<object> Missing(DbaUnavailable why) => DbaSection<object>.Missing(why);
}
