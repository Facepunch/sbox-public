namespace Sandbox.ModelDoc.Schema;

/// <summary>Which native <c>MODELDOC_NODE_ATTRIBUTE*</c> macro shape declared an attribute.</summary>
public enum ModelDocAttributeKind
{
	/// <summary>MODELDOC_NODE_ATTRIBUTE( member, name, getter, setter, settings ) - single member value.</summary>
	Value,

	/// <summary>MODELDOC_NODE_ATTRIBUTE_ARRAY( member, name, getter, getForModify, settings ) - member is a resizable array.</summary>
	Array,

	/// <summary>MODELDOC_NODE_ATTRIBUTE_INLINESTRUCT( member, name, getter, getForModify, settings ) - member is a nested struct serialized inline.</summary>
	InlineStruct,

	/// <summary>MODELDOC_NODE_ATTRIBUTE_NO_MEMBER( dataType, name, getter, setter, settings ) - no backing member, getter/setter only.</summary>
	NoMember,

	/// <summary>MODELDOC_NODE_OVERRIDE_BASE_ATTRIBUTE( member, name, getter, setter, settings ) - overrides a base class's member-backed attribute.</summary>
	OverrideValue,

	/// <summary>MODELDOC_NODE_OVERRIDE_BASE_ATTRIBUTE_NO_MEMBER( dataType, name, getter, setter, settings ) - overrides a base class's no-member attribute.</summary>
	OverrideNoMember,
}
