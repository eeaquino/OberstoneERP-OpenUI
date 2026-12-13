using Microsoft.AspNetCore.SignalR;

namespace OpenUI.Shared;

// Reject reattachment before Blazor transfers the renderer, even if the old socket
// hasn't disconnected yet. A gateway identity is fixed for one WebSocket only.
internal sealed class FreshCircuitFilter : IHubFilter
{
    public ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (invocation.Context.User is not ApiUser { IsCurrent: true })
        {
            invocation.Context.Abort();
            throw new HubException("Session expired. Reload to continue.");
        }
        return invocation.HubMethod.Name switch
        {
            "ConnectCircuit" or "PauseCircuit" => ValueTask.FromResult<object?>(false),
            "ResumeCircuit" => ValueTask.FromResult<object?>(null),
            _ => next(invocation)
        };
    }
}
