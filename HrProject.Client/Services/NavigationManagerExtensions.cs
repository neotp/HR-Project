using Microsoft.AspNetCore.Components;

namespace HrProject.Client.Services;

public static class NavigationManagerExtensions
{
    public static string ToAppUrl(this NavigationManager navigation, string? path = null)
    {
        return navigation.ToAbsoluteUri((path ?? string.Empty).TrimStart('/')).ToString();
    }

    public static void NavigateToApp(
        this NavigationManager navigation,
        string? path = null,
        bool forceLoad = false,
        bool replace = false)
    {
        navigation.NavigateTo(navigation.ToAppUrl(path), forceLoad, replace);
    }
}
