namespace Shokunin.Modules.Definitions.Domain;

/// <summary>Which engine a definition belongs to, and therefore which loader validates it at publish.
/// Named "Kind" rather than "Type" so it never reads as System.Type at a call site.</summary>
public enum DefinitionKind
{
    Workflow,
    Statechart,
}
