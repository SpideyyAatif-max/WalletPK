using Microsoft.AspNetCore.Http.Features;

namespace WalletPK.Gateway.Hardening;

/// <summary>
/// Response headers and request size limits at the edge (M16.2, OWASP API4 and API8). Every response says it
/// is not to be sniffed, framed or cached (balances and statements must not linger in a shared cache or the
/// browser's), and a request body may not exceed 1 MB, except the selfie frames of a face check.
/// </summary>
public static class GatewayHardeningExtensions
{
    /// <summary>The largest request body in general: the biggest JSON the API takes is a few kilobytes.</summary>
    public const long MaxBodyBytes = 1024 * 1024;

    /// <summary>The face check takes up to 10 frames of at most 700,000 characters each (StepUpService).</summary>
    public const long MaxFaceCheckBodyBytes = 8 * 1024 * 1024;

    public const string FaceCheckPath = "/api/identity/step-up/face";

    /// <summary>Adds the headers and the size limit. Goes before the proxy.</summary>
    public static WebApplication UseGatewayHardening(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!app.Environment.IsDevelopment())
        {
            app.UseHsts();
        }

        app.Use(async (context, next) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            {
                size.MaxRequestBodySize = context.Request.Path.StartsWithSegments(FaceCheckPath, StringComparison.OrdinalIgnoreCase)
                    ? MaxFaceCheckBodyBytes
                    : MaxBodyBytes;
            }

            if (context.Request.ContentLength > MaxBodyFor(context.Request.Path))
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await context.Response.WriteAsJsonAsync(
                    new { title = "Request too large", status = 413, code = "request.too_large" },
                    context.RequestAborted);
                return;
            }

            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.XContentTypeOptions = "nosniff";
                headers.XFrameOptions = "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                headers.ContentSecurityPolicy = "frame-ancestors 'none'";
                if (string.IsNullOrEmpty(headers.CacheControl))
                {
                    headers.CacheControl = "no-store";
                }

                return Task.CompletedTask;
            });

            await next(context);
        });

        return app;
    }

    private static long MaxBodyFor(PathString path) =>
        path.StartsWithSegments(FaceCheckPath, StringComparison.OrdinalIgnoreCase) ? MaxFaceCheckBodyBytes : MaxBodyBytes;
}
