using System.Runtime.CompilerServices;
using Guardrails.Cli;

namespace Guardrails.Integration.Tests.Containment;

/// <summary>
/// Turns the launch-time hook check (#848) off for this assembly: most tests use a fake <c>claude</c> that speaks no API
/// and counts its calls. <see cref="ContainmentHookCheckTests"/> turns it back on for its own flow.
/// </summary>
internal static class ContainmentHookCheckIsolation
{
    [ModuleInitializer]
    internal static void TurnOff() => ContainmentHookPhase.EnabledByDefault = false;
}
