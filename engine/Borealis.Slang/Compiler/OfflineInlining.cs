using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Borealis.Slang;

/// <summary>Keep [NoInlineOffline] helpers callable through spirv-opt without constraining the driver.</summary>
internal static class OfflineInlining
{
	const string Attribute = "NoInlineOffline";
	const string Tag = "Borealis.NoInlineOffline";
	const string Marker = "spirv_asm { %marker = OpCopyObject $$uint $(0u); OpDecorateString %marker UserSemantic \"" + Tag + "\"; };";
	const uint OpFunction = 54, OpCopyObject = 83, OpDecorateString = 5632, UserSemantic = 5635, DontInline = 2;

	public static string Rewrite( string source, bool optimizeAfter )
	{
		if ( source is null || !source.Contains( Attribute, StringComparison.Ordinal ) ) return source;

		var bare = ShaderDeclaration.Masked( source ).Bare;
		StringBuilder result = null;
		var start = 0;
		void Visit( int from, int to )
		{
			foreach ( var member in SurfaceSyntax.Members( source, bare, from, to ) )
			{
				if ( !member.HasBody ) continue;
				var body = bare.IndexOf( '{', member.Start ) + 1;
				if ( member.Method is null )
				{
					if ( bare.AsSpan( body, member.End - body ).Contains( Attribute, StringComparison.Ordinal ) ) Visit( body, member.End - 1 );
					continue;
				}

				if ( member.Attributes.FirstOrDefault( a => a.Name == Attribute && a.Arguments.Count == 0 ) is not { } attribute ) continue;
				result ??= new StringBuilder( source.Length );
				result.Append( source, start, attribute.Index - start ).Append( "noinline" );
				start = attribute.Index + Attribute.Length;
				result.Append( source, start, body - start );
				if ( optimizeAfter ) result.Append( Marker );
				start = body;
			}
		}

		Visit( 0, bare.Length );
		return result?.Append( source, start, source.Length - start ).ToString() ?? source;
	}

	// Slang doesn't emit user semantics on functions. Tag a local copy, then move its decoration to the enclosing
	// function before spirv-opt deletes the copy. The decoration follows specializations and survives ID renumbering.
	public static bool Attach( Span<uint> words )
	{
		Dictionary<uint, int> copies = null;
		uint function = 0;
		for ( int i = 5; i < words.Length; i += Length( words[i..] ) )
		{
			var op = words[i..];
			switch ( op[0] & 0xffff )
			{
				case OpDecorateString when IsMarker( op ):
					(copies ??= new())[op[1]] = i + 1;
					break;
				case OpFunction:
					if ( copies is null ) return false;
					function = op[2];
					break;
				case OpCopyObject when copies is not null && copies.Remove( op[2], out var target ):
					words[target] = function;
					if ( copies.Count == 0 ) return true;
					break;
			}
		}

		return false;
	}

	/// <summary>Remove our decorations and only the DontInline bit of the functions they mark.</summary>
	public static Span<uint> Finish( Span<uint> words )
	{
		var functions = new HashSet<uint>();
		int start = 5, write = 5;
		for ( int i = 5; i < words.Length; )
		{
			var op = words[i..];
			var length = Length( op );
			if ( (op[0] & 0xffff) == OpDecorateString && IsMarker( op ) )
			{
				functions.Add( op[1] );
				words[start..i].CopyTo( words[write..] );
				write += i - start;
				start = i + length;
			}
			else if ( (op[0] & 0xffff) == OpFunction && functions.Remove( op[2] ) )
			{
				op[3] &= ~DontInline;
				if ( functions.Count == 0 ) break;
			}
			i += length;
		}

		words[start..].CopyTo( words[write..] );
		return words[..(write + words.Length - start)];
	}

	static bool IsMarker( Span<uint> op ) => Length( op ) == 3 + Tag.Length / 4 + 1 && op[2] == UserSemantic &&
		MemoryMarshal.AsBytes( op[3..] ).StartsWith( "Borealis.NoInlineOffline\0"u8 );

	static int Length( Span<uint> op )
	{
		var length = (int)(op[0] >> 16);
		if ( length == 0 || length > op.Length ) throw new InvalidDataException( "Malformed SPIR-V" );
		return length;
	}
}
