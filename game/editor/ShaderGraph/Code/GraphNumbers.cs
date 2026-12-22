using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

/// <summary>Numeric field representations shared by graph import, editing and shader generation.</summary>
internal static class GraphNumbers
{
	// Slang arithmetic distinguishes positive and negative zero.
	internal static bool SameBits( ReadOnlySpan<float> a, ReadOnlySpan<float> b ) =>
		MemoryMarshal.AsBytes( a ).SequenceEqual( MemoryMarshal.AsBytes( b ) );

	internal static bool AreFinite( ReadOnlySpan<float> values )
	{
		foreach ( var value in values )
			if ( !float.IsFinite( value ) ) return false;
		return true;
	}

	// The engine serializes colors as RGBA vectors or arrays with white in omitted channels.
	// Also accept hex swatches from earlier ShaderGraph saves.
	internal static Color? ReadColor( JsonNode stored )
	{
		if ( stored is JsonValue value )
		{
			if ( value.TryGetValue<Vector4>( out var rgba ) && rgba.IsFinite ) return (Color)rgba;
			if ( value.GetValueKind() == JsonValueKind.String ) return ParseColor( value.ToString() );
		}
		if ( stored is not JsonArray { Count: <= 4 } channels ) return null;
		var color = Color.White;
		for ( int i = 0; i < channels.Count; ++i )
		{
			if ( channels[i] is not JsonValue channel || !channel.TryGetValue<float>( out var n ) || !float.IsFinite( n ) ) return null;
			color[i] = n;
		}
		return color;
	}

	// Keep the full precision of material defaults. Only the sampled texture uses byte channels.
	internal static string FormatColor( Color color ) => FormatComponents( [color.r, color.g, color.b, color.a] );

	internal static Color? ParseColor( string text )
	{
		var trimmed = text.AsSpan().TrimStart();
		if ( trimmed.IsEmpty ) return null;
		// Color.Parse also interprets space-separated numbers as bytes. Graph components are floats.
		if ( trimmed[0] == '#' || char.IsLetter( trimmed[0] ) )
		{
			if ( Color.Parse( text ) is {} color && ((Vector4)color).IsFinite ) return color;
		}
		else if ( Vector4.TryParse( text, out var rgba ) && rgba.IsFinite ) return (Color)rgba;
		return null;
	}

	internal static void ReadConstant( string node, JsonNode stored, Span<float> values )
	{
		var width = values.Length;
		// The engine's array converters fill omitted vector channels with zero and color channels with one.
		values.Fill( width == 4 && stored is JsonArray ? 1f : 0f );
		if ( stored == null || (width > 1 && stored is JsonArray { Count: 0 }) ) return;
		var count = ReadComponents( node, "Value", stored, values );
		if ( count != width && !(stored is JsonArray && count < width) )
			throw GraphCompileException.At( node, "Value", $"Enter {width} numeric components for this constant." );
	}

	/// <summary>Read engine vector representations and validate even the channels a narrower socket discards.</summary>
	internal static int ReadComponents( string node, string port, JsonNode stored, Span<float> values )
	{
		if ( stored is JsonArray array )
		{
			if ( array.Count is < 1 or > 4 ) throw GraphCompileException.At( node, port, "Enter one to four numeric components." );
			for ( int i = 0; i < array.Count; ++i )
			{
				var component = Number( array[i], i );
				if ( i < values.Length ) values[i] = component;
			}
			return array.Count;
		}
		if ( stored is JsonObject xy && (xy.ContainsKey( "x" ) || xy.ContainsKey( "y" )) )
		{
			var x = xy.ContainsKey( "x" ) ? Number( xy["x"], 0 ) : 0;
			var y = xy.ContainsKey( "y" ) ? Number( xy["y"], 1 ) : 0;
			values[0] = x;
			if ( values.Length > 1 ) values[1] = y;
			return 2;
		}
		if ( stored is not JsonValue scalar ) throw GraphCompileException.At( node, port, "Enter a numeric value." );
		if ( scalar.TryGetValue<float>( out var number ) )
		{
			values[0] = Finite( number, 0 );
			return 1;
		}
		if ( !scalar.TryGetValue<string>( out var vector ) )
		{
			var width = CopyVector( scalar, values, node, port );
			if ( width != 0 ) return width;
			if ( scalar.TryGetValue<double>( out var precise ) )
			{
				values[0] = Finite( (float)precise, 0 );
				return 1;
			}
			vector = scalar.ToString();
		}
		var text = vector.AsSpan().Trim();
		if ( text.StartsWith( "[" ) && text.EndsWith( "]" ) ) text = text[1..^1];
		Span<Range> parts = stackalloc Range[5];
		var count = text.SplitAny( parts, " ,;\t\r\n", StringSplitOptions.RemoveEmptyEntries );
		if ( count is < 1 or > 4 ) throw GraphCompileException.At( node, port, "Enter one to four numeric components." );
		for ( int i = 0; i < count; ++i )
		{
			if ( !float.TryParse( text[parts[i]], NumberStyles.Float, CultureInfo.InvariantCulture, out number ) || !float.IsFinite( number ) )
				throw InvalidComponent( node, port, i );
			if ( i < values.Length ) values[i] = number;
		}
		return count;

		float Finite( float component, int index ) => float.IsFinite( component ) ? component :
			throw InvalidComponent( node, port, index );

		float Number( JsonNode component, int index ) =>
			component is JsonValue value && value.TryGetValue<float>( out var n ) && float.IsFinite( n ) ? n :
			throw InvalidComponent( node, port, index );
	}

	private static GraphCompileException InvalidComponent( string node, string port, int index ) =>
		GraphCompileException.At( node, port, $"Component {index + 1} needs a finite number." );

	// Match the engine vector converters. Hotload clears JsonTypeInfo held by JsonValue wrappers around structs.
	internal static JsonValue Encode( ReadOnlySpan<float> values, string format = "G9" ) => values.Length switch
	{
		1 => JsonValue.Create( values[0] ),
		>= 2 and <= 4 => JsonValue.Create( FormatComponents( values, format ) ),
		_ => throw new ArgumentOutOfRangeException( nameof(values) )
	};

	private static int CopyVector( JsonValue value, Span<float> result, string node, string port )
	{
		if ( value.TryGetValue<Vector2>( out var xy ) ) return Copy( [xy.x, xy.y], result );
		if ( value.TryGetValue<Vector3>( out var xyz ) ) return Copy( [xyz.x, xyz.y, xyz.z], result );
		if ( value.TryGetValue<Vector4>( out var xyzw ) ) return Copy( [xyzw.x, xyzw.y, xyzw.z, xyzw.w], result );
		return 0;

		int Copy( ReadOnlySpan<float> source, Span<float> destination )
		{
			// Decoding also checks channels discarded by a narrower socket.
			for ( int i = 0; i < source.Length; ++i )
				if ( !float.IsFinite( source[i] ) ) throw InvalidComponent( node, port, i );
			source[..Math.Min( source.Length, destination.Length )].CopyTo( destination );
			return source.Length;
		}
	}

	// An asset vector has at most four single-precision components. Format them straight
	// into the writer's UTF-8 representation without allocating a temporary string.
	internal static void WriteVector( Utf8JsonWriter writer, ReadOnlySpan<float> values )
	{
		Span<byte> text = stackalloc byte[80];
		int length = 0;
		foreach ( var value in values )
		{
			if ( length > 0 ) text[length++] = (byte)',';
			if ( !value.TryFormat( text[length..], out int count, "R", CultureInfo.InvariantCulture ) )
				throw new ArgumentOutOfRangeException( nameof(values) );
			length += count;
		}
		writer.WriteStringValue( text[..length] );
	}

	internal static string FormatComponents( ReadOnlySpan<float> values, string format = "R", string separator = "," )
	{
		var text = new DefaultInterpolatedStringHandler( 0, values.Length, CultureInfo.InvariantCulture, stackalloc char[64] );
		for ( int i = 0; i < values.Length; i++ )
		{
			if ( i > 0 ) text.AppendLiteral( separator );
			text.AppendFormatted( values[i], format );
		}
		return text.ToStringAndClear();
	}
}
