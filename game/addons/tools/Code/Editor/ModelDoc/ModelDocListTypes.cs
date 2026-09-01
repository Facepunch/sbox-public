using Sandbox;
using Sandbox.ModelDoc.Editing;
using System;
using System.Linq;

namespace Editor.ModelDoc;

// Property types that send a few list members to ModelDoc's own controls (ModelDocListControls) instead of the generic list editor.
internal sealed class ModelDocRemapList;
internal sealed class ModelDocMeshNameList;
internal sealed class ModelDocImportFilter;

internal static class ModelDocListTypes
{
	public static Type GetEditorType( ModelDocProperty property ) => (property.Name, ModelDocKv3Bridge.Unwrap( property.Value )) switch
	{
		("remaps", Kv3ArrayValue array ) when array.Values.All( x => x is Kv3ObjectValue ) => typeof( ModelDocRemapList ),
		("meshes", Kv3ArrayValue array ) when array.Values.All( x => x is Kv3StringValue ) => typeof( ModelDocMeshNameList ),
		("import_filter", Kv3ObjectValue ) => typeof( ModelDocImportFilter ),
		_ => null
	};
}
