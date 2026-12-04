using System.Net;
using FF.AgentCollaboration.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class WorkbenchAccess
{
    // 写请求的页面凭据已由中间件核对，绑定设备经独立的环回入口接入。
    internal static bool HasPage(HttpContext http) => http.Request.Headers.ContainsKey("X-FF-View");
    internal static bool IsLoopback(HttpContext http) =>
        http.Connection.LocalIpAddress is { } local && IPAddress.IsLoopback(local) &&
        http.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);

    internal static string DeviceScope(HttpContext http) =>
        (string?)http.Items["workbench-device"] ?? WorkbenchEvents.LocalDevice;

    internal static bool IsBoundRemote(HttpContext http) => DeviceScope(http).StartsWith("device:",StringComparison.Ordinal);
    private static bool FullControlPage(HttpContext http) => IsLoopback(http) && HasPage(http);

    internal static T RequireLoopback<T>(this T route,string? error=null) where T:IEndpointConventionBuilder =>
        route.Require(IsLoopback,error);

    internal static T RequirePage<T>(this T route,string error) where T:IEndpointConventionBuilder =>
        route.Require(HasPage,error);

    internal static T RequireFullControlPage<T>(this T route,string? error=null) where T:IEndpointConventionBuilder =>
        route.Require(FullControlPage,error);

    internal static T RequirePhysicalLocalPage<T>(this T route) where T:IEndpointConventionBuilder =>
        route.Require(http=>FullControlPage(http) && !IsBoundRemote(http));

    internal static T RequireBoundRemotePage<T>(this T route) where T:IEndpointConventionBuilder =>
        route.Require(http=>IsBoundRemote(http) && FullControlPage(http));

    internal static T RequireLocalCliAction<T>(this T route,string action) where T:IEndpointConventionBuilder =>
        route.Require(http=>IsLoopback(http) && !IsBoundRemote(http) && !http.Request.Headers.ContainsKey("Origin") &&
            http.Request.Headers["X-FF-Access"]==action);

    internal static RouteHandlerBuilder RequireFullControlFor<T>(this RouteHandlerBuilder route,Func<T,bool> required,string error) =>
        route.RequireFor(required,FullControlPage,error);

    internal static RouteHandlerBuilder RequireLoopbackFor<T>(this RouteHandlerBuilder route,Func<T,bool> required,string error) =>
        route.RequireFor(required,IsLoopback,error);

    private static RouteHandlerBuilder RequireFor<T>(this RouteHandlerBuilder route,Func<T,bool> required,Func<HttpContext,bool> allowed,string error) =>
        route.AddEndpointFilter((invocation,next)=> !required(invocation.Arguments.OfType<T>().Single()) || allowed(invocation.HttpContext)
            ? next(invocation) : Denied(error));

    private static T Require<T>(this T route,Func<HttpContext,bool> allowed,string? error=null) where T:IEndpointConventionBuilder =>
        route.AddEndpointFilter((invocation,next)=>allowed(invocation.HttpContext) ? next(invocation) : Denied(error));

    private static ValueTask<object?> Denied(string? error) => ValueTask.FromResult<object?>(error==null
        ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Json(new {error},statusCode:StatusCodes.Status403Forbidden));
}
