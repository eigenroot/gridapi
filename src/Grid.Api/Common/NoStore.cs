namespace Grid.Api.Common;

/// <summary>Marks every response of an endpoint group <c>Cache-Control: no-store</c>.</summary>
public static class NoStore
{
    public static async ValueTask<object?> Filter(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return await next(context);
    }
}
