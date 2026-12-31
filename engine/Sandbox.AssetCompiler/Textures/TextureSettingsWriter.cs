using System.Globalization;
using System.Text;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>Writes texture settings as DMX text, the form <c>.vtex</c> files have.</summary>
sealed class TextureSettingsWriter
{
	readonly StringBuilder text = new( "<!-- dmx encoding keyvalues2_noids 1 format vtex 1 -->\n" );
	int depth;

	public static byte[] Write( TextureSettings settings )
	{
		if ( settings.Sequences is not null ) throw new InvalidOperationException( "Sprite sheets are only written as JSON" );
		var writer = new TextureSettingsWriter();
		writer.Settings( settings );
		return Encoding.UTF8.GetBytes( writer.text.ToString() );
	}

	void Settings( TextureSettings settings )
	{
		Line( "\"CDmeVtex\"" );
		Block( '{', '}', () =>
		{
			List( "m_inputTextureArray", "element_array", settings.Inputs, input => Element( "CDmeInputTexture", () =>
			{
				Field( "m_name", "string", input.Name );
				Field( "m_fileName", "string", input.File );
				Field( "m_colorSpace", "string", input.ColorSpace );
				Field( "m_fileExt", "string", input.Suffix );
				Field( "m_typeString", "string", input.Type );
				Field( "m_bPassThroughToCompiledVtex", "bool", input.PassThrough );
				Field( "m_n3DSliceCount", "int", input.SliceCount );
				Field( "m_n3DSliceWidth", "int", input.SliceWidth );
				Field( "m_n3DSliceHeight", "int", input.SliceHeight );
				List( "m_imageProcessorArray", "element_array", input.Processors, Processor );
			} ) );
			Field( "m_outputTypeString", "string", settings.Type );
			Field( "m_outputFormat", "string", settings.Format );
			Field( "m_outputClearColor", "vector4", settings.ClearColor );
			Field( "m_nOutputMinDimension", "int", settings.MinSize );
			Field( "m_nOutputMaxDimension", "int", settings.MaxSize );
			Field( "m_nOutputDimensionReduce", "int", settings.Reduce );
			List( "m_textureOutputChannelArray", "element_array", settings.Channels, channel => Element( "CDmeTextureOutputChannel", () =>
			{
				List( "m_inputTextureArray", "string_array", channel.Inputs, input => Line( Quote( input ) ) );
				Field( "m_srcChannels", "string", channel.From );
				Field( "m_dstChannels", "string", channel.To );
				Indent().Append( "\"m_mipAlgorithm\" " );
				Processor( channel.Mips );
				Field( "m_outputColorSpace", "string", channel.ColorSpace );
			} ) );
			Field( "m_vClamp", "vector3", settings.Clamp );
			Field( "m_bNoLod", "bool", settings.NoLod );
			Field( "m_bHiddenAssetFlag", "bool", settings.Hidden );
			Field( "m_nDisplayRectWidth", "int", settings.DisplayWidth );
			Field( "m_nDisplayRectHeight", "int", settings.DisplayHeight );
			Field( "m_nMotionVectorsMaxDistanceInPixels", "int", settings.MotionVectorDistance );
		} );
	}

	void Processor( TextureProcessor processor ) => Element( "CDmeImageProcessor", () =>
	{
		Field( "m_algorithm", "string", processor.Algorithm );
		Field( "m_stringArg", "string", processor.Option );
		Field( "m_vFloat4Arg", "vector4", processor.Values );
	} );

	StringBuilder Indent()
	{
		// Something can be on the line already, which an element then goes on with
		return text[^1] == '\n' ? text.Append( '\t', depth ) : text;
	}

	void Line( string line ) => Indent().Append( line ).Append( '\n' );

	void Block( char open, char close, Action inside )
	{
		Line( open.ToString() );
		depth++;
		inside();
		depth--;
		Line( close.ToString() );
	}

	void Element( string type, Action inside )
	{
		Line( Quote( type ) );
		Block( '{', '}', inside );
	}

	void List<T>( string name, string type, List<T> items, Action<T> write )
	{
		Line( $"{Quote( name )} {Quote( type )}" );
		Block( '[', ']', () =>
		{
			for ( var i = 0; i < items.Count; i++ )
			{
				write( items[i] );
				if ( i < items.Count - 1 ) text.Insert( text.Length - 1, ',' );
			}
		} );
	}

	void Field( string name, string type, object value )
	{
		var words = value switch
		{
			bool flag => flag ? "1" : "0",
			System.Numerics.Vector3 vector => string.Create( CultureInfo.InvariantCulture, $"{vector.X:R} {vector.Y:R} {vector.Z:R}" ),
			System.Numerics.Vector4 vector => string.Create( CultureInfo.InvariantCulture, $"{vector.X:R} {vector.Y:R} {vector.Z:R} {vector.W:R}" ),
			_ => Convert.ToString( value, CultureInfo.InvariantCulture ),
		};
		Line( $"{Quote( name )} {Quote( type )} {Quote( words )}" );
	}

	static string Quote( string words ) => $"\"{words.Replace( "\\", "\\\\" ).Replace( "\"", "\\\"" )}\"";
}
