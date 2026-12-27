namespace BifrostQL.Server
{
    /// <summary>
    /// The one text for a feature an app asks for without the optional package that holds it.
    /// Every such feature stops the startup with it: a warning would leave an app running
    /// without its login or its events.
    /// </summary>
    internal static class MissingPackage
    {
        /// <param name="asked">What asked for the feature, as a clause: a setting's name (never its
        /// value) or a call, e.g. <c>'Cdc:NatsUrl' is set</c>.</param>
        /// <param name="package">The package that holds the feature.</param>
        /// <param name="call">The call that registers it.</param>
        /// <param name="alternative">Another way out, as a clause after "or"; null when there is none.</param>
        public static InvalidOperationException Error(
            string asked, string package, string call, string? alternative = null) =>
            new($"{asked}, but the package {package} is not registered. Add the package and call {call}"
                + (alternative is null ? "." : $", or {alternative}."));
    }
}
