using Borealis.Gpu;
using Borealis.Vulkan;
using System.Threading;

namespace Borealis.Backend;

/// <summary>Per-object material overrides, including lightmap and light probe parameters. Dynamic constants share the pass buffer so draws can reuse descriptor sets at different offsets.</summary>
internal sealed class ObjectLayer
{
	/// <summary>Last applied <see cref="BackendParameters.Version"/>.</summary>
	public int Version = int.MinValue;

	/// <summary>The combos it sets, as a key: interned, so equal keys are the same string; empty for none.</summary>
	public string Combos = "";

	object cacheIdentity;
	readonly Dictionary<(uint Name, int Size, bool Dynamic), (long Frame, int Version, long Offset, BufferHandle Buffer, MaterialObjectCache.Kept Kept)> constants = new();

	/// <summary>Returns the offset of the layer's constant data. Dynamic bindings use this frame's pass buffer, while static bindings share material storage by content.</summary>
	public long Constants( MaterialObjectCache cache, uint name, int size, byte[] data, bool dynamic, int version, out BufferHandle passBuffer )
	{
		var frame = cache.Frame;
		lock ( constants )
		{
			if ( !ReferenceEquals( cacheIdentity, cache.Identity ) )
			{
				constants.Clear();
				cacheIdentity = cache.Identity;
			}

			if ( constants.TryGetValue( (name, size, dynamic), out var found ) && found.Version == version
				&& (dynamic ? found.Frame == frame : found.Kept.TryTouch( frame )) )
			{
				passBuffer = found.Buffer;
				return found.Offset;
			}

			var bytes = data.AsSpan( 0, Math.Min( data.Length, size ) );
			MaterialObjectCache.Kept kept = null;

			long offset;
			passBuffer = default;
			if ( dynamic )
			{
				offset = cache.AllocatePassConstants( size, out var target, out passBuffer );
				bytes.CopyTo( target );
				target[bytes.Length..].Clear();
			}
			else
			{
				kept = cache.KeepPassConstantsEntry( bytes, size );
				offset = kept.Offset;
			}

			constants[(name, size, dynamic)] = (frame, version, offset, passBuffer, kept);
			return offset;
		}
	}

	/// <summary>The layer for <paramref name="parameters"/>, brought up to date with them; its names go in <paramref name="cache"/>'s.</summary>
	public static ObjectLayer Of( BackendParameters parameters, MaterialObjectCache cache )
	{
		var layer = Volatile.Read( ref parameters.Layer );
		if ( layer is null )
		{
			Interlocked.CompareExchange( ref parameters.Layer, new ObjectLayer(), null );
			layer = parameters.Layer;
		}

		var version = parameters.Version;
		if ( Volatile.Read( ref layer.Version ) == version ) return layer;

		lock ( layer )
		{
			if ( layer.Version == version ) return layer;

			var names = scratchNames ??= new();
			var combos = scratchCombos ??= new();
			names.Clear();
			combos.Clear();
			parameters.Names( names, combos );
			cache.AddLayerNames( names );
			layer.Combos = ComboKey( combos, layer.Combos );
			Volatile.Write( ref layer.Version, version );
		}

		return layer;
	}

	[ThreadStatic] static HashSet<uint> scratchNames;
	[ThreadStatic] static Dictionary<uint, int> scratchCombos;
	[ThreadStatic] static List<KeyValuePair<uint, int>> scratchSorted;
	[ThreadStatic] static System.Text.StringBuilder scratchKey;

	/// <summary>The combos as a key, by name (<see cref="Combos"/>): <paramref name="current"/> when it's the same.</summary>
	internal static string ComboKey( Dictionary<uint, int> combos, string current )
	{
		if ( combos.Count == 0 ) return "";

		var sorted = scratchSorted ??= new();
		sorted.Clear();
		foreach ( var combo in combos ) sorted.Add( combo );
		sorted.Sort( static ( a, b ) => a.Key.CompareTo( b.Key ) );

		var key = scratchKey ??= new();
		key.Clear();
		foreach ( var (combo, value) in sorted ) key.Append( combo ).Append( '=' ).Append( value ).Append( ';' );
		if ( key.Equals( current.AsSpan() ) ) return current;

		// Look up by characters so switching back to a known combination allocates no string.
		var length = key.Length;
		var chars = scratchChars ??= new char[256];
		if ( chars.Length < length ) scratchChars = chars = new char[Math.Max( length, chars.Length * 2 )];
		key.CopyTo( 0, chars, 0, length );
		var span = chars.AsSpan( 0, length );
		lock ( comboKeys )
		{
			if ( comboKeys.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue( span, out var known ) ) return known;
			var made = string.Intern( new string( span ) );
			comboKeys.Add( made );
			return made;
		}
	}

	static readonly HashSet<string> comboKeys = new( StringComparer.Ordinal );

	[ThreadStatic] static char[] scratchChars;

	// Cache the last object/lighting pair to avoid joining keys on repeated draws.
	(string Own, string Lighting, string Joined) joined;

	/// <summary>This layer's combos then <paramref name="lighting"/>'s, as one interned key.</summary>
	public string JoinedWith( string lighting )
	{
		lock ( this )
		{
			if ( !ReferenceEquals( joined.Own, Combos ) || !ReferenceEquals( joined.Lighting, lighting ) ) joined = (Combos, lighting, string.Intern( Combos + "|" + lighting ));
			return joined.Joined;
		}
	}
}
