namespace Glacier.Studio.Tests;

using System;
using System.Threading.Tasks;
using Bunit;
using Glacier.Studio.Components;

internal static class StudioBunitTestExtensions
{
    public static async Task<IRenderedComponent<GlacierStudioMain>> RenderSettledStudioAsync(this TestContext bunit)
    {
        var cut = bunit.RenderComponent<GlacierStudioMain>();
        await cut.Instance.WaitForStartupTasksAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await cut.InvokeAsync(() => { });
        return cut;
    }
}
