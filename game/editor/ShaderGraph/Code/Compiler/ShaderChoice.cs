using Sandbox;
using System;
using System.Text;

namespace Editor.ShaderGraph;

// Most choices bind a uniform. Sampler declarations change the shader, while
// import settings such as texture compression only affect the published asset.
internal enum ChoicePreview { Uniform, Declaration, ImportOnly }

/// <summary>An enum setting shared by asset import, the native property editor, MCP and shader generation.</summary>
public abstract class ShaderChoice( string name, string[] options, int defaultIndex )
{
	public string Name { get; } = name;
	public string Description { get; init; }
	internal string Label { get; } = name.ToTitleCase();
	public string[] Options { get; } = options;
	internal virtual string[] SerializedOptions => Options;
	public string Default => Options[defaultIndex];
	internal string SettingsKey { get; init; }
	internal ChoicePreview Preview { get; init; }
	internal int DefaultIndex => defaultIndex;

	// Leave sampler, texture import and material switch settings in Properties.
	internal bool ShowOnNode => SettingsKey == null && Preview != ChoicePreview.ImportOnly;
	internal abstract DisplayInfo[] Labels { get; }

	// A runtime texture bypasses the material processor, including inside a function.
	internal int PreviewIndex( GraphNode node ) => this == SurfaceCompiler.TextureProcessor && node.TextureAttribute
		? SurfaceCompiler.NoProcessor : node.SelectedIndex( this );

	internal int Read( GraphNode node )
	{
		var index = node.SelectedIndex( this );
		return index >= 0 ? index : throw GraphCompileException.At( node.Id, Name, $"Choose {string.Join( ", ", Options )} for {Name}." );
	}

	// Resolve each spelling once, including aliases and non-contiguous enum values.
	internal (byte[] Name, int Index)[] EncodedOptions =>
		field ??= Array.ConvertAll( Options, name => (Encoding.UTF8.GetBytes( name ), Index( name )) );

	internal abstract int Index( string value );
	internal virtual SerializedProperty Property( GraphNode node, Action<int> set ) => null;
}

public sealed class ShaderChoice<T>( string name, Func<string, string> import = null, T defaultValue = default ) :
	ShaderChoice( name, Enum.GetNames<T>(), Array.IndexOf( values, defaultValue ) ) where T : struct, Enum
{
	[SkipHotload] private static readonly T[] values = Enum.GetValues<T>();

	internal override DisplayInfo[] Labels => field ??= DisplayInfo.ForEnumValues( typeof( T ) );

	internal T ReadValue( GraphNode node ) => values[Read( node )];

	internal override int Index( string value ) =>
		value != null && !value.Contains( ',' ) && Enum.TryParse<T>( import?.Invoke( value ) ?? value, true, out var parsed )
			? Array.IndexOf( values, parsed ) : -1;

	internal override SerializedProperty Property( GraphNode node, Action<int> set ) =>
		EditorTypeLibrary.CreateProperty( Name, () =>
		{
			var index = node.SelectedIndex( this );
			return index < 0 ? defaultValue : values[index];
		}, v => set( Array.IndexOf( values, v ) ),
			[new TitleAttribute( Label ), new DescriptionAttribute( Description ), new DefaultValueAttribute( defaultValue )] );
}

internal sealed partial class SurfaceCompiler
{
	// Specialize the saved shader and bind a uniform selector when editing the same choice live.
	private string SelectChoice( GraphNode node, ShaderChoice choice, Func<int, string> expression )
	{
		var selected = choice.Read( node );
		if ( !preview ) return expression( selected );
		var field = BindPreview( node, choice.Name, [selected] );
		// Emit the outer tests first so each branch is copied only once.
		var code = Work.BeginExpression();
		int last = choice.Options.Length - 1;
		for ( int i = last; i > 0; --i )
			code.Append( $"({field} == {i} ? {expression( i )} : " );
		return code.Append( expression( 0 ) ).Append( ')', last ).ToString();
	}
}
