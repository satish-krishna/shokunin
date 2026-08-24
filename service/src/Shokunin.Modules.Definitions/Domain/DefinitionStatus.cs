namespace Shokunin.Modules.Definitions.Domain;

/// <summary>Deprecation is a flag, never a delete. A hard delete would strand every entity pinned to
/// that version and fail at dispatch time, far from the delete that caused it — so a deprecated
/// version stops appearing in the default listing and cannot be pinned by new entities, while
/// remaining readable forever.</summary>
public enum DefinitionStatus
{
    Active,
    Deprecated,
}
