using System.Buffers.Binary;
using System.Text;

namespace Sandbox.AssetCompiler.Resources;

[Flags]
public enum InputFlags : uint
{
	None = 0,

	/// <summary>The compile goes ahead without it, and again if it appears.</summary>
	Optional = 1,

	/// <summary>It was there.</summary>
	Exists = 2,

	/// <summary>Another asset's compiled output.</summary>
	Game = 4,
}

/// <param name="Path">Relative to its mod's root.</param>
/// <param name="Mod">The mod it's in.</param>
/// <param name="Checksum">Low 32 bits of its XXH3-64.</param>
public sealed record EditInput( string Path, string Mod, uint Checksum, InputFlags Flags )
{
	/// <summary>The path of the source of the compiled file this is, or null if it's another kind of file.</summary>
	public string ReadSource => Flags.HasFlag( InputFlags.Game ) && Path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? Path[..^2] : null;
}

public sealed record EditArgument( string Name, string Type, uint Fingerprint, uint Default );

public sealed record EditSpecial( string Name, string Compiler, uint Fingerprint, uint Data );

/// <summary>
/// What a compiled file was built from (its REDI block): the inputs, arguments and compiler versions that say whether it's
/// current, and what tools show of it.
/// </summary>
public sealed class EditInfo
{
	const int ArrayCount = 10;

	internal const string GeneratedName = "IsChildResource";

	public List<EditInput> Inputs { get; } = [];

	/// <summary>What a child was made from. Its parent has these as inputs, so only checks of the child by itself need them.</summary>
	public List<EditInput> MoreInputs { get; } = [];
	public List<EditArgument> Arguments { get; } = [];
	public List<EditSpecial> Special { get; } = [];

	/// <summary>Files that belong with it, by path and mod, which has a * before it for one the game reads.</summary>
	public List<(string Path, string Mod)> Related { get; } = [];

	/// <summary>Paths of the files that belong with it: the ones the game reads, or the ones its source is made with.</summary>
	public IEnumerable<string> RelatedFiles( bool ofGame ) => Related.Where( x => x.Mod.StartsWith( '*' ) == ofGame ).Select( x => x.Path );
	public List<string> Children { get; } = [];
	public List<(string Name, int Value)> Ints { get; } = [];

	/// <summary>It was made for another asset, from data that one gave it, so it has no source of its own.</summary>
	public bool IsGenerated => Ints.Exists( x => x is (GeneratedName, not 0 ) );

	/// <summary>The other assets whose compiled files it was made from.</summary>
	public IEnumerable<string> Reads => Inputs.Select( x => x.ReadSource ).OfType<string>();

	public List<(string Name, float Value)> Floats { get; } = [];
	public List<(string Name, string Value)> Strings { get; } = [];

	public byte[] ToBlock()
	{
		var stream = new ResourceStream();
		stream.Allocate( ArrayCount * 8 );

		void Array<T>( int index, List<T> items, int size, Action<int, T> write )
		{
			var start = stream.Allocate( items.Count * size, 8 );
			stream.SetArray( index * 8, start, items.Count );
			for ( var i = 0; i < items.Count; i++ ) write( start + i * size, items[i] );
		}

		void Input( int at, EditInput input )
		{
			stream.SetString( at, input.Path );
			stream.SetString( at + 4, input.Mod );
			stream.Set( at + 8, input.Checksum );
			stream.Set( at + 12, (uint)input.Flags );
		}

		Array( 0, Inputs, 16, Input );
		Array( 1, MoreInputs, 16, Input );
		Array( 2, Arguments, 16, ( at, x ) =>
		{
			stream.SetString( at, x.Name );
			stream.SetString( at + 4, x.Type );
			stream.Set( at + 8, x.Fingerprint );
			stream.Set( at + 12, x.Default );
		} );
		Array( 3, Special, 16, ( at, x ) =>
		{
			stream.SetString( at, x.Name );
			stream.SetString( at + 4, x.Compiler );
			stream.Set( at + 8, x.Fingerprint );
			stream.Set( at + 12, x.Data );
		} );
		Array( 5, Related, 8, ( at, x ) =>
		{
			stream.SetString( at, x.Path );
			stream.SetString( at + 4, x.Mod );
		} );
		Array( 6, Children, 16, ( at, x ) =>
		{
			stream.Set( at, ResourceNames.Id( x ) );
			stream.SetString( at + 8, x );
		} );
		Array( 7, Ints, 8, ( at, x ) =>
		{
			stream.SetString( at, x.Name );
			stream.Set( at + 4, x.Value );
		} );
		Array( 8, Floats, 8, ( at, x ) =>
		{
			stream.SetString( at, x.Name );
			stream.Set( at + 4, x.Value );
		} );
		Array( 9, Strings, 8, ( at, x ) =>
		{
			stream.SetString( at, x.Name );
			stream.SetString( at + 4, x.Value );
		} );
		return stream.ToArray();
	}

	/// <summary>Reads a REDI block. Compiled files can come from anywhere, so every offset is checked.</summary>
	public static EditInfo Read( ReadOnlySpan<byte> block )
	{
		var info = new EditInfo();
		if ( block.Length < ArrayCount * 8 ) throw new InvalidDataException( "Edit info is cut short" );

		foreach ( var at in Items( block, 0, 16 ) ) info.Inputs.Add( Input( block, at ) );
		foreach ( var at in Items( block, 1, 16 ) ) info.MoreInputs.Add( Input( block, at ) );
		foreach ( var at in Items( block, 2, 16 ) ) info.Arguments.Add( new( Text( block, at ), Text( block, at + 4 ), UInt( block, at + 8 ), UInt( block, at + 12 ) ) );
		foreach ( var at in Items( block, 3, 16 ) ) info.Special.Add( new( Text( block, at ), Text( block, at + 4 ), UInt( block, at + 8 ), UInt( block, at + 12 ) ) );
		foreach ( var at in Items( block, 5, 8 ) ) info.Related.Add( (Text( block, at ), Text( block, at + 4 )) );
		foreach ( var at in Items( block, 6, 16 ) ) info.Children.Add( Text( block, at + 8 ) );
		foreach ( var at in Items( block, 7, 8 ) ) info.Ints.Add( (Text( block, at ), (int)UInt( block, at + 4 )) );
		foreach ( var at in Items( block, 8, 8 ) ) info.Floats.Add( (Text( block, at ), BitConverter.UInt32BitsToSingle( UInt( block, at + 4 ) )) );
		foreach ( var at in Items( block, 9, 8 ) ) info.Strings.Add( (Text( block, at ), Text( block, at + 4 )) );
		return info;
	}

	static EditInput Input( ReadOnlySpan<byte> block, int at ) => new( Text( block, at ), Text( block, at + 4 ), UInt( block, at + 8 ), (InputFlags)UInt( block, at + 12 ) );

	static uint UInt( ReadOnlySpan<byte> block, int at ) => BinaryPrimitives.ReadUInt32LittleEndian( block[at..] );

	static int[] Items( ReadOnlySpan<byte> block, int index, int size )
	{
		var at = index * 8;
		var count = (int)UInt( block, at + 4 );
		if ( count == 0 ) return [];

		var start = (long)at + (int)UInt( block, at );
		if ( count < 0 || start < 0 || start + (long)count * size > block.Length ) throw new InvalidDataException( "Edit info runs off the end" );
		return Enumerable.Range( 0, count ).Select( i => (int)start + i * size ).ToArray();
	}

	static string Text( ReadOnlySpan<byte> block, int at )
	{
		var offset = (int)UInt( block, at );
		if ( offset == 0 ) return "";

		var start = (long)at + offset;
		if ( start < 0 || start >= block.Length ) throw new InvalidDataException( "Edit info string is outside it" );
		var text = block[(int)start..];
		var end = text.IndexOf( (byte)0 );
		return Encoding.UTF8.GetString( end < 0 ? text : text[..end] );
	}
}
