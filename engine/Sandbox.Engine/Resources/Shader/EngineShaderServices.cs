using Borealis.Shaders;
using static Sandbox.Shader;

namespace Sandbox;

internal static class EngineShaderServices
{
	internal static ShaderSchema ReadSchema( Shader shader )
	{
		var schema = new ShaderSchema { Variables = [], Combos = [] };

		// A Slang compile describes its material inputs in its module (MaterialInputs), not here: an empty schema, as before
		if ( shader.ReadCompiled() is not { } data || CompiledShaderFormat.IsSlang( data ) ) return schema;

		var features = Borealis.Source2.Shaders.Source2ShaderReader.Read( data, shader.ResourcePath ).Features;
		if ( features is null ) return schema;

		for ( int i = 0; i < features.StaticCombos.Length; i++ )
		{
			var combo = features.StaticCombos[i];
			schema.Combos.Add( new ComboDescription { Name = combo.Name, Group = combo.Group, Min = combo.Min, Max = combo.Max, Index = i, Values = combo.Strings ?? [] } );
		}

		foreach ( var v in features.Variables )
		{
			schema.Variables.Add( new VariableDescription
			{
				Name = v.Name,
				Type = v.Register switch
				{
					RegisterType.ConstantBuffer => "ConstantBuffer",
					RegisterType.Bool => "Bool",
					RegisterType.Int4 => "Int4",
					RegisterType.Float4 => "Float4",
					RegisterType.Texture => "Texture",
					_ => v.Register.ToString(),
				},
				AttributeName = v.Attribute,
				SourceType = SourceName( v.Source ),
				UiType = v.UiType >= 0 && v.UiType < UiTypes.Length ? UiTypes[v.UiType] : UiTypes[0],
				UiGroup = v.UiGroup,
				UiStep = v.UiStep,
				FloatMin = Vector( v.FloatMin ),
				FloatMax = Vector( v.FloatMax ),
				DefaultInputTexture = v.DefaultTexture,
				FloatDefault = Vector( v.FloatDefault ),
				IntDefault = v.IntDefault is { Length: 4 } d ? new Vector4( d[0], d[1], d[2], d[3] ) : default,
				TextureEnding = v.TextureEnding,
			} );
		}

		return schema;
	}

	// The material editor's widget for each UI type, as vfx named them
	static readonly string[] UiTypes = ["Unknown", "Slider", "Color", "Texture", "VectorText", "CheckBox"];

	static Vector4 Vector( float[] v ) => v is { Length: 4 } ? new Vector4( v[0], v[1], v[2], v[3] ) : default;

	// The names vfx gave each source (s_shaderVariableSource): the artist's and the engine's own are marked with underscores
	static string SourceName( VariableSource source ) => source switch
	{
		VariableSource.Material => "__SetByArtist__",
		VariableSource.Attribute => "__Attribute__",
		VariableSource.FeatureToInt => "__FeatureToInt__",
		VariableSource.FeatureToBool => "__FeatureToBool__",
		VariableSource.FeatureToFloat => "__FeatureToFloat__",
		VariableSource.RenderStateLiteral => "__RenderStateLiteral__",
		VariableSource.Expression => "__Expression__",
		VariableSource.MaterialAndExpression => "__SetByArtistAndExpression__",
		_ => source.ToString(),
	};

}
