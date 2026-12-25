using AgentRepos.Core.Updates;

namespace AgentRepos.AppParts;

static class UpdateTexts
{
    /// <summary>Null when there is nothing to tell.</summary>
    public static string? Of(UpdateState s, Version current) => s switch
    {
        { Release: null } or { Step: UpdateStep.None } => null,
        { Step: UpdateStep.Loading } => $"AgentRepos {s.Release.Version} is loading: {s.Percent} %." + (s.Now ? " The app then closes and opens again." : ""),
        { Step: UpdateStep.Ready } => $"AgentRepos {s.Release.Version} is ready. The update starts when the app ends.",
        { Problem: { } p } => $"The update to AgentRepos {s.Release.Version} did not work. {p}",
        _ => $"AgentRepos {s.Release.Version} is available. You use {current}."
    };
}
