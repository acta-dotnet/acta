using Acta.AspNetCore;

namespace Acta.Dashboard;

/// <summary>
/// Host-facing options for <c>MapActa</c>: the dashboard UI knobs plus the inherited endpoint
/// options (controls, permissions, authorization hook, and <see cref="Advanced"/>).
/// </summary>
public sealed class ActaDashboardOptions : ActaEndpointOptions
{
    private readonly ActaDashboardAdvancedOptions _advanced;

    public ActaDashboardOptions()
        : this(new ActaDashboardAdvancedOptions()) { }

    private ActaDashboardOptions(ActaDashboardAdvancedOptions advanced)
        : base(advanced)
    {
        _advanced = advanced;
    }

    /// <summary>Advanced dashboard and endpoint security, confirmation, and forwarding settings.</summary>
    public override ActaDashboardAdvancedOptions Advanced => _advanced;

    /// <summary>Serve a host page that loads the Vite dev server instead of embedded assets.</summary>
    internal bool UseViteDevServer { get; set; }

    /// <summary>Vite dev server origin used when <see cref="UseViteDevServer"/> is set.</summary>
    internal string ViteDevServerUrl { get; set; } = "http://localhost:5173";
}

/// <summary>Advanced dashboard and endpoint settings on <see cref="ActaDashboardOptions"/>.</summary>
public sealed class ActaDashboardAdvancedOptions : ActaEndpointAdvancedOptions
{
    /// <summary>Whether dashboard responses carry the security headers, including CSP.</summary>
    public bool AddSecurityHeaders { get; set; } = true;
}
