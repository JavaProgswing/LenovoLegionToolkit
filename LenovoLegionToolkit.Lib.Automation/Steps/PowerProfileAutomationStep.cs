using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using Newtonsoft.Json;

namespace LenovoLegionToolkit.Lib.Automation.Steps;

/// <summary>Applies a Modes profile (power mode + Windows/GPU/display tweaks + Cool Mode) from an action.</summary>
[method: JsonConstructor]
public class PowerProfileAutomationStep(Guid profileId) : IAutomationStep
{
    private readonly PowerProfileController _controller = IoCContainer.Resolve<PowerProfileController>();

    public Guid ProfileId { get; } = profileId;

    public Task<bool> IsSupportedAsync() => Task.FromResult(true);

    public IReadOnlyList<PowerProfile> GetProfiles() => _controller.Profiles;

    public async Task RunAsync(AutomationContext context, AutomationEnvironment environment, CancellationToken token)
    {
        if (_controller.Find(ProfileId) is null)
            return;

        await _controller.ApplyAsync(ProfileId).ConfigureAwait(false);
    }

    public IAutomationStep DeepCopy() => new PowerProfileAutomationStep(ProfileId);
}
