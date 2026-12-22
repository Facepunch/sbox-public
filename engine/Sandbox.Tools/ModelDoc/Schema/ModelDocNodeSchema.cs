using System.Collections.Generic;

namespace Sandbox.ModelDoc.Schema;

public sealed class ModelDocNodeSchema
{
	public string ClassName { get; }
	public string SerializedName { get; }

	// "" only for CModelDocNode, the hierarchy root.
	public string BaseClassName { get; }

	public bool IsAbstract => CreationBehavior == ModelDocNodeCreationBehavior.Abstract;
	public ModelDocNodeCreationBehavior CreationBehavior { get; }
	public ModelDocNamespace Namespace { get; }
	public IReadOnlyList<string> ValidParents { get; }
	public string OutlinerIcon { get; }
	public string Description { get; }
	public bool NotCreatedInEditor { get; }
	public bool AllowsChildrenOfAnyType { get; }

	// Declared on this class only, not inherited.
	public IReadOnlyList<ModelDocAttributeSchema> Attributes { get; }

	public bool HasCustomTransfer { get; }

	public ModelDocNodeSchema(
		string className,
		string serializedName,
		string baseClassName,
		ModelDocNodeCreationBehavior creationBehavior = ModelDocNodeCreationBehavior.Standard,
		ModelDocNamespace @namespace = ModelDocNamespace.Default,
		IReadOnlyList<string> validParents = null,
		string outlinerIcon = "",
		string description = "",
		bool notCreatedInEditor = false,
		bool allowsChildrenOfAnyType = false,
		IReadOnlyList<ModelDocAttributeSchema> attributes = null,
		bool hasCustomTransfer = false )
	{
		ClassName = className;
		SerializedName = serializedName;
		BaseClassName = baseClassName;
		CreationBehavior = creationBehavior;
		Namespace = @namespace;
		ValidParents = validParents ?? [];
		OutlinerIcon = outlinerIcon;
		Description = description;
		NotCreatedInEditor = notCreatedInEditor;
		AllowsChildrenOfAnyType = allowsChildrenOfAnyType;
		Attributes = attributes ?? [];
		HasCustomTransfer = hasCustomTransfer;
	}
}
