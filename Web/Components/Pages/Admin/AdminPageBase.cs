using LoggingWayMaster.Web.Admin;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;

namespace LoggingWayMaster.Web.Components.Pages.Admin;

// Every admin page checks the visitor before loading anything. Non admins (signed out included) get a plain 404,
// same as AdminEndpoints, so the panel does not advertise itself
public abstract class AdminPageBase : ComponentBase
{
    [Inject] protected WebSession Session { get; set; } = null!;
    [Inject] protected AdminData Data { get; set; } = null!;
    [Inject] protected NavigationManager Nav { get; set; } = null!;
    [CascadingParameter] public HttpContext? HttpContext { get; set; }

    protected WebUser Me { get; private set; } = null!;
    // False until the visitor is known to be an admin and LoadAsync ran, pages render nothing before that
    protected bool Ready { get; private set; }

    protected sealed override async Task OnParametersSetAsync()
    {
        Ready = false;
        if (await Session.GetUserAsync() is not { IsAdmin: true } me)
        {
            Nav.NotFound();
            return;
        }
        Me = me;
        await LoadAsync(HttpContext?.RequestAborted ?? default);
        Ready = true;
    }

    protected virtual Task LoadAsync(CancellationToken ct) => Task.CompletedTask;
}
