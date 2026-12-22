namespace FF.AgentCollaboration.Signaling;

// No host data or request forwarding here. The encrypted parent owns all API access.
internal static class PortalUi
{
    internal static void Map(WebApplication app, Uri origin)
    {
        var assembly=typeof(PortalUi).Assembly;
        const string prefix="PortalUI/";
        var types=new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
        foreach(var name in assembly.GetManifestResourceNames().Where(n=>n.StartsWith(prefix,StringComparison.Ordinal)))
        {
            var path=name[prefix.Length..];
            if(path=="index.html" || !types.TryGetContentType(path,out var mime)) continue;
            app.MapGet("/"+path,(HttpContext context)=>{
                context.Response.Headers["X-Content-Type-Options"]="nosniff";
                return Results.Stream(assembly.GetManifestResourceStream(name)!,mime);
            });
        }
        using var reader=new StreamReader(assembly.GetManifestResourceStream(prefix+"index.html")
            ?? throw new InvalidOperationException("缺少工作台静态资源，请先构建 web。"));
        var html=reader.ReadToEnd().Replace("<head>","<head><script src=\"/portal/proxy.js\"></script><script src=\"/portal/bridge.js\"></script>")
            .Replace("/manifest.webmanifest","/portal/manifest.webmanifest");
        var host=origin.GetLeftPart(UriPartial.Authority);
        app.MapGet("/portal/bridge",(HttpContext context)=>{
            context.Response.Headers.ContentSecurityPolicy =
                $"default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'none'; img-src blob: {host}/assets/ {host}/platform-mark.svg; media-src blob:; frame-src blob:; worker-src 'self'; manifest-src 'self'; frame-ancestors 'self'; object-src 'none'; base-uri 'none'; form-action 'none'";
            context.Response.Headers["Referrer-Policy"]="no-referrer";
            context.Response.Headers["X-Content-Type-Options"]="nosniff";
            return Results.Content(html,"text/html; charset=utf-8");
        });
    }
}
