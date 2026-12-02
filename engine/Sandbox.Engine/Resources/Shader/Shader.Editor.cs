namespace Sandbox;

public partial class Shader
{
	/// <summary>
	/// Returns a schema representing the variables and combos in this shader.
	/// This is used by the material editor to show UI for editing shader parameters.
	/// </summary>
	public ShaderSchema Schema
	{
		get
		{
			var schema = new ShaderSchema { Variables = [], Combos = [] };

			// A Slang compile describes its material inputs in its module (MaterialInputs), not here: an empty schema, as before
			if ( ReadCompiled() is not { } data || Sandbox.ShaderCompiler.ShaderFormat.IsSlangCompiled( data ) ) return schema;

			var features = Borealis.Source2.Shaders.ShaderFile.Read( data, ResourcePath ).Features;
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
						Borealis.Source2.Shaders.RegisterType.ConstantBuffer => "ConstantBuffer",
						Borealis.Source2.Shaders.RegisterType.Bool => "Bool",
						Borealis.Source2.Shaders.RegisterType.Int4 => "Int4",
						Borealis.Source2.Shaders.RegisterType.Float4 => "Float4",
						Borealis.Source2.Shaders.RegisterType.Texture => "Texture",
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
	}

	// The material editor's widget for each UI type, as vfx named them
	static readonly string[] UiTypes = ["Unknown", "Slider", "Color", "Texture", "VectorText", "CheckBox"];

	static Vector4 Vector( float[] v ) => v is { Length: 4 } ? new Vector4( v[0], v[1], v[2], v[3] ) : default;

	// The names vfx gave each source (s_shaderVariableSource): the artist's and the engine's own are marked with underscores
	static string SourceName( Borealis.Source2.Shaders.VariableSource source ) => source switch
	{
		Borealis.Source2.Shaders.VariableSource.Material => "__SetByArtist__",
		Borealis.Source2.Shaders.VariableSource.Attribute => "__Attribute__",
		Borealis.Source2.Shaders.VariableSource.FeatureToInt => "__FeatureToInt__",
		Borealis.Source2.Shaders.VariableSource.FeatureToBool => "__FeatureToBool__",
		Borealis.Source2.Shaders.VariableSource.FeatureToFloat => "__FeatureToFloat__",
		Borealis.Source2.Shaders.VariableSource.RenderStateLiteral => "__RenderStateLiteral__",
		Borealis.Source2.Shaders.VariableSource.Expression => "__Expression__",
		Borealis.Source2.Shaders.VariableSource.MaterialAndExpression => "__SetByArtistAndExpression__",
		_ => source.ToString(),
	};

	/// <summary>
	/// The shader's compiled file (<c>.shader_c</c>): what an anonymous shader was compiled to, else the file beside its path
	/// in the game's content; null when there's none.
	/// </summary>
	internal byte[] ReadCompiled()
	{
		if ( Compiled is not null ) return Compiled;
		if ( string.IsNullOrEmpty( ResourcePath ) ) return null;

		try
		{
			if ( Graphics.BorealisVulkanContent?.TryRead( ResourcePath ) is { } data ) return data;

			var fs = FileSystem.Mounted;
			var file = ResourcePath + "_c";
			return fs is not null && fs.FileExists( file ) ? fs.ReadAllBytes( file ).ToArray() : null;
		}
		catch ( System.IO.IOException )
		{
			return null;
		}
	}

	public struct VariableDescription
	{
		public string Name { get; set; }
		public string Type { get; set; }
		public string AttributeName { get; set; }
		public string SourceType { get; set; }
		public string UiType { get; set; }
		public string UiGroup { get; set; }
		public float UiStep { get; set; }
		public Vector4 FloatMin { get; set; }
		public Vector4 FloatMax { get; set; }

		public string DefaultInputTexture { get; set; }
		public Vector4 FloatDefault { get; set; }
		public Vector4 IntDefault { get; set; }

		public string TextureEnding { get; set; }
	}

	public struct ComboDescription
	{
		public string Name { get; set; }
		public string Group { get; set; }
		public int Min { get; set; }
		public int Max { get; set; }
		public int Index { get; set; }
		public string[] Values { get; set; }
	}

	public class ShaderSchema
	{
		public List<VariableDescription> Variables { get; set; }
		public List<ComboDescription> Combos { get; set; }
	}

}
