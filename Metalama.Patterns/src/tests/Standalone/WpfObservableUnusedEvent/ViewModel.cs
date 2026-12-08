using Metalama.Patterns.Observability;

namespace Repro;

[Observable]
public partial class ViewModel
{
    public string? Name { get; set; }
}
