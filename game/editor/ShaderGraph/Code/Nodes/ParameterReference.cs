namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	// Keep the owner's channel layout without inheriting its inline value editor or asset settings.
	internal static NodeDefinition ReferenceType( NodeDefinition type )
	{
		var resource = type.Name is "Texture3D" or "Texture2DArray";
		var sample = type.HasImage && !resource;
		var cube = type.Name == "TextureCube";
		var branch = type.Name == "Branch";
		var layout = sample ? NodeCatalog.TextureLayout( cube ) : branch ? ParameterBranch : type;
		var title = sample ? "Sample " + (cube ? "Cubemap" : "Texture") : branch ? "Switch Reference" : type.DisplayName + " Reference";
		return new( type.Name + "Reference", layout.Inputs, layout.Outputs,
			(c, node, _) => c.Reference( node, type ), InputWidth: layout.InputWidth, ResultWidth: layout.ResultWidth,
			InputWidths: layout.InputWidths, OutputWidths: layout.OutputWidths, Parameters: resource ? type.Parameters : null, Category: type.Category, Title: title )
		{
			RequiresUniformFlow = layout.RequiresUniformFlow, PortLabels = layout.PortLabels, Domain = layout.Domain,
			ReferenceKind = type.Name, IsPure = type.IsPure, Choices = resource ? type.Choices : sample ? SamplerChoices : [],
			ComponentSource = layout.ComponentSource, InputDescriptions = layout.InputDescriptions, OutputDescriptions = layout.OutputDescriptions,
			Description = "Uses a shared parameter. Double-click to edit its declaration."
		};
	}

	private Value Reference( GraphNode node, NodeDefinition type )
	{
		var owner = node.ParameterSource == null ? null : graph.FindNodeOrDefault( node.ParameterSource );
		if ( owner?.Kind != type.Name || owner.BindingName( type ) == null )
			throw GraphCompileException.At( node.Id, null, "Missing parameter. Replace this reference from the blackboard." );

		ReferencedNodes?.Add( owner.Id );
		if ( type.Name is "Texture3D" or "Texture2DArray" ) return SampleVolume( node, owner );
		if ( type.HasImage ) return SampleTexture( node, type.Name == "TextureCube", owner );
		if ( type.Name == "Branch" ) return Branch( node, owner );
		if ( type.Name == "MultiSwitch" ) return ChooseInput( node, owner );
		if ( type.Name == "Boolean" ) return BooleanValue( owner );
		return Constant( owner, type.ConstantWidth );
	}
}
