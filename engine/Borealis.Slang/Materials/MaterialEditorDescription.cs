using System.Globalization;
using System.Text;

namespace Borealis.Slang;

/// <summary>
/// The native material editor's view of a shader only a module describes (no compiled <c>.shader_c</c>): a
/// <see cref="MaterialSchema"/> written in the lines <c>CVfx::DescribeUi</c> wrote (src/vfx/vfx_ui_description.cpp), which
/// the editor reads back into its variable descriptions. See docs/reference/borealis-standalone-modules.md ("Material editor").
/// </summary>
public static class MaterialEditorDescription
{
	/// <summary>
	/// The description of <paramref name="module"/> for these feature values: a <c>featurelines</c> line holding its FEATURES
	/// lines (tab-free, newlines as <c>\n</c>), the <c>feature</c> and <c>rule</c> records the editor lists them by
	/// (<see cref="DescribeFeatures"/>), then a line per UI variable the state uses and per literal attribute.
	/// </summary>
	public static string Describe( PassModule module, IReadOnlyDictionary<string, int> features ) => Write( MaterialSchema.Read( module, features ) );

	/// <summary><paramref name="schema"/> as <see cref="Describe"/> writes it.</summary>
	public static string Write( MaterialSchema schema )
	{
		var text = new StringBuilder();
		text.Append( "featurelines\t" ).Append( schema.FeatureLines.Replace( "\r", "" ).Replace( "\n", "\\n" ).Replace( "\t", " " ) ).Append( '\n' );
		WriteFeatures( text, schema.Features, schema.Rules );

		// In name order, as vfx lists them (the first of a group the editor meets names the group's sort key)
		foreach ( var p in schema.Properties )
		{
			if ( p.Texture is { } texture )
			{
				Variable( text, p.Name, p.Type, InputTextureRegister, p.Ui, p.Group.Text, p.Step, p.Default, null, null,
					texture.FileEnding, texture.DefaultFile, texture.Srgb ? SrgbColorSpace : LinearColorSpace, texture.MinBits, texture.Processor );
				continue;
			}

			var register = p.Kind switch { MaterialSchema.PropertyKind.Float => Float4Register, MaterialSchema.PropertyKind.Bool => BoolRegister, _ => Int4Register };
			Variable( text, p.Name, p.Type, register, p.Ui, p.Group.Text, p.Step, p.Default, p.Min, p.Max, "", "", 0, -1, "" );
		}

		// What the editor maps a face's uvs by: the representative texture's first input
		if ( schema.RepresentativeInput is { } representative ) text.Append( "representative\t" ).Append( representative ).Append( '\n' );

		foreach ( var a in schema.Attributes )
		{
			var type = a.Kind switch { "Bool" => "bool", "Float3" => "float3", "Texture" => "sampler2D", _ => "float" };
			// One the features decide is evaluated for this state (vfx keeps it as an expression)
			text.Append( a.IsExpression ? "attributeexpression\t" : "attribute\t" ).Append( a.Name ).Append( "\ttype=" ).Append( type ).Append( "\tvalue=" ).Append( Floats( Pad( a.Value ) ) ).Append( '\n' );
		}

		return text.ToString();
	}

	/// <summary>
	/// The <c>feature</c> and <c>rule</c> records of a text of FEATURES lines, as the material editor lists a shader's
	/// features and their rules: one <c>feature</c> record per feature (its range, group, value names, and whether
	/// <c>FeatureUpgrade</c> hides it and seeds new materials with a value), then one <c>rule</c> record per rule naming its
	/// declared features (<c>F_A=-1</c> for any value but 0, <c>F_A=2</c> for one value) and its message.
	/// </summary>
	public static string DescribeFeatures( string featureLines )
	{
		var (features, rules) = MaterialSchema.ReadFeatures( featureLines );
		var text = new StringBuilder();
		WriteFeatures( text, features, rules );
		return text.ToString();
	}

	static void WriteFeatures( StringBuilder text, IReadOnlyList<MaterialSchema.Feature> features, IReadOnlyList<MaterialSchema.Rule> rules )
	{
		foreach ( var f in features )
			text.Append( CultureInfo.InvariantCulture, $"feature\t{f.Name}\tmin={f.Min}\tmax={f.Max}\tgroup={f.Group}\tstrings={string.Join( "|", f.ValueNames )}\thidden={(f.Hidden ? 1 : 0)}\tnewdefault={f.NewDefault}\n" );

		foreach ( var rule in rules )
		{
			text.Append( "rule\t" ).Append( rule.Kind.ToString() ).Append( rule.Count.ToString( CultureInfo.InvariantCulture ) );
			foreach ( var (feature, value) in rule.Features )
				text.Append( ' ' ).Append( feature ).Append( '=' ).Append( value.ToString( CultureInfo.InvariantCulture ) );
			text.Append( "\tmessage=" ).Append( rule.Message ).Append( '\n' );
		}
	}

	/// <summary>Feature values from <c>"F_A=1 F_B=2"</c>.</summary>
	public static Dictionary<string, int> ParseFeatureValues( string text )
	{
		var values = new Dictionary<string, int>( StringComparer.Ordinal );
		foreach ( var pair in (text ?? "").Split( ' ', StringSplitOptions.RemoveEmptyEntries ) )
		{
			var parts = pair.Split( '=' );
			if ( parts.Length == 2 && int.TryParse( parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value ) ) values[parts[0]] = value;
		}

		return values;
	}

	// VfxRegisterType_t and VfxColorSpace_t (src/common/vfx/vfx_shader_params.h)
	const int BoolRegister = 1, Int4Register = 2, Float4Register = 3, InputTextureRegister = 7;
	const int LinearColorSpace = 0, SrgbColorSpace = 1;

	// vfx's bounds for a variable without a range
	static readonly float[] Lowest = [-1e9f, -1e9f, -1e9f, -1e9f];
	static readonly float[] Highest = [1e9f, 1e9f, 1e9f, 1e9f];
	static readonly int[] LowestInt = [-999999999, -999999999, -999999999, -999999999];
	static readonly int[] HighestInt = [999999999, 999999999, 999999999, 999999999];

	/// <summary>A variable as vfx describes it: the int values are the float ones truncated, or vfx's bounds without a range.</summary>
	static void Variable( StringBuilder text, string name, string type, int register, string ui, string group, float step, float[] fdefault, float[] fmin, float[] fmax,
		string ending, string file, int colorSpace, int bits, string processor )
	{
		var idefault = Truncated( fdefault );
		var imin = fmin is null ? LowestInt : Truncated( fmin );
		var imax = fmax is null ? HighestInt : Truncated( fmax );
		fmin ??= Lowest;
		fmax ??= Highest;
		text.Append( "variable\t" ).Append( name )
			.Append( "\ttype=" ).Append( type ).Append( "\tregister=" ).Append( register ).Append( "\tsource=0\tui=" ).Append( ui )
			.Append( "\tgroup=" ).Append( group ).Append( "\tstep=" ).Append( step.ToString( "G9", CultureInfo.InvariantCulture ) )
			.Append( "\tfdefault=" ).Append( Floats( fdefault ) ).Append( "\tfmin=" ).Append( Floats( fmin ) ).Append( "\tfmax=" ).Append( Floats( fmax ) )
			.Append( "\tidefault=" ).Append( Ints( idefault ) ).Append( "\timin=" ).Append( Ints( imin ) ).Append( "\timax=" ).Append( Ints( imax ) )
			.Append( "\tending=" ).Append( ending ).Append( "\tfile=" ).Append( file ).Append( "\tcolorspace=" ).Append( colorSpace )
			.Append( "\tbits=" ).Append( bits ).Append( "\tprocessor=" ).Append( processor ).Append( '\n' );
	}

	static string Floats( float[] values ) => string.Join( ' ', values.Take( 4 ).Select( v => v.ToString( "G9", CultureInfo.InvariantCulture ) ) );
	static string Ints( int[] values ) => string.Join( ' ', values.Take( 4 ).Select( v => v.ToString( CultureInfo.InvariantCulture ) ) );

	static float[] Pad( float[] values )
	{
		var padded = new float[4];
		if ( values is not null ) Array.Copy( values, padded, Math.Min( 4, values.Length ) );
		return padded;
	}

	static int[] Truncated( float[] values ) => [.. values.Select( v => (int)v )];
}
