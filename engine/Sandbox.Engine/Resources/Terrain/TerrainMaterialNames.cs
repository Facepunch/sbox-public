using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>
/// Which material is at each place in a terrain's list. Its texels only have places, so each region is stored with these too: a merge can
/// bring in ground that was painted before the list changed, or while it did.
/// </summary>
internal sealed class TerrainMaterialNames
{
	// As many as a texel can tell apart
	public const int Most = 32;

	// Neither is there for one that can't be named
	private readonly record struct Name( Guid Id, string Path )
	{
		public bool HasPathOf( Name other ) => Path.Length > 0 && string.Equals( Path, other.Path, StringComparison.OrdinalIgnoreCase );
		public bool HasIdOf( Name other ) => Id != default && Id == other.Id;
		public bool HasBothOf( Name other ) => HasPathOf( other ) && Id == other.Id;
		public bool IsNone => Id == default && Path.Length == 0;
	}

	private readonly Name[] _names;

	// A bit for each place that texels show the material of
	private readonly uint _used;

	private TerrainMaterialNames( IEnumerable<Name> names, uint used = uint.MaxValue )
	{
		_names = [.. names];
		_used = used;
	}

	/// <summary>The names of a terrain's materials. Null if it has none.</summary>
	public static TerrainMaterialNames Of( IReadOnlyCollection<TerrainMaterial> materials ) =>
		materials is not { Count: > 0 } ? null : new( materials.Select( x => new Name( x?.Guid ?? default, Resource.FixPath( x?.ResourcePath ) ) ) );

	/// <summary>The names in the JSON of a terrain's materials. Null if it has none.</summary>
	public static TerrainMaterialNames Of( JsonNode materials )
	{
		return materials is not JsonArray { Count: > 0 } list ? null : new( list.Select( Read ) );

		static Name Read( JsonNode json )
		{
			var properties = BlobDataSerializer.PropertiesOf( json as JsonObject );
			_ = Guid.TryParse( Text( Property( "Id" ) ), out var id );
			return new( id, Resource.FixPath( Text( json as JsonValue ?? Property( "Path" ) ) ) );

			JsonNode Property( string name ) => properties.FirstOrDefault( x => x.Key == name ).Value;
			static string Text( JsonNode json ) => json is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.Deserialize<string>() : null;
		}
	}

	/// <summary>These, saying which of them some texels show.</summary>
	public TerrainMaterialNames UsedBy( ReadOnlySpan<uint> control )
	{
		uint used = 0;
		foreach ( uint packed in control )
		{
			var texel = new CompactTerrainMaterial( packed );
			used |= 1u << texel.BaseTextureId;
			if ( texel.BlendFactor > 0 ) used |= 1u << texel.OverlayTextureId;
		}

		return new( _names.Take( Most ), used );
	}

	public static TerrainMaterialNames Read( ReadOnlySpan<byte> data )
	{
		var stream = ByteStream.CreateReader( data );
		try
		{
			uint used = stream.Read<uint>();
			var names = new List<Name>();
			for ( int count = stream.Read<int>(); count > 0; count-- ) names.Add( new( stream.Read<Guid>(), stream.Read<string>() ?? "" ) );
			return new( names, used );
		}
		finally
		{
			stream.Dispose();
		}
	}

	public byte[] ToBytes()
	{
		var stream = ByteStream.Create( 1024 );
		try
		{
			stream.Write( _used );
			stream.Write( _names.Length );
			foreach ( var name in _names )
			{
				stream.Write( name.Id );
				stream.Write( name.Path );
			}

			return stream.ToArray();
		}
		finally
		{
			stream.Dispose();
		}
	}

	/// <summary>
	/// Where each of these is in a list, or -1 if it's not in it any more. Null if those that are used are all in the same places. Those that aren't
	/// there by name have been replaced if there's something none of these is next to what was next to them, or in their place. It's the same
	/// whichever are used, so all of a terrain's regions agree.
	/// </summary>
	public int[] IndicesIn( TerrainMaterialNames list )
	{
		if ( list._names.AsSpan().StartsWith( _names ) ) return null;

		// A file that's been moved has its id, and one that's been made again has its path. But a copy has the id of the file it's from, and a new
		// file can have the path of one that's been moved. So the surest are found first, and none of the others are what those are
		var found = Enumerable.Repeat( -1, _names.Length ).ToArray();
		Find( ( a, b ) => a.HasBothOf( b ) );
		Find( ( a, b ) => a.HasIdOf( b ) );
		Find( ( a, b ) => a.HasPathOf( b ) );
		Replace();
		return found.Index().All( x => x.Item == x.Index || !IsUsed( x.Index ) ) ? null : found;

		void Find( Func<Name, Name, bool> isSame )
		{
			var surer = found.ToArray();
			for ( int i = 0; i < Math.Min( found.Length, list._names.Length ); i++ )
			{
				if ( found[i] < 0 && !found.Contains( i ) && isSame( _names[i], list._names[i] ) ) found[i] = i;
			}

			for ( int i = 0; i < found.Length; i++ )
			{
				if ( found[i] >= 0 ) continue;

				// Two can be the same one, if there's only one now
				var same = Enumerable.Range( 0, list._names.Length ).Where( x => !surer.Contains( x ) && isSame( _names[i], list._names[x] ) ).ToArray();
				found[i] = same.Where( x => !found.Contains( x ) ).Concat( same ).FirstOrDefault( -1 );
			}
		}

		// Some in a row are replaced in the same order, from both ends of it
		void Replace()
		{
			var isNamed = found.Select( x => x >= 0 ).ToArray();
			for ( int i = 0; i < found.Length; i++ )
				if ( i == 0 || found[i - 1] >= 0 ) Take( i, i == 0 ? 0 : found[i - 1] + 1 );

			for ( int i = found.Length - 1; i >= 0; i-- )
				if ( i == found.Length - 1 || found[i + 1] >= 0 ) Take( i, (i == found.Length - 1 ? list._names.Length : found[i + 1]) - 1 );

			for ( int i = 0; i < found.Length; i++ ) Take( i, i );

			// The rest of a row could be anything else that's new. Once there are no more, some were removed too and there's nothing to say
			// which, so they share the one beside them. Paint that's been made the same can't be told apart again, so that's last
			for ( int i = 1; i < found.Length; i++ ) TakeAny( i, i - 1 );
			for ( int i = found.Length - 2; i >= 0; i-- ) TakeAny( i, i + 1 );

			void Take( int i, int place )
			{
				if ( found[i] < 0 && place >= 0 && place < list._names.Length && !found.Contains( place ) ) found[i] = place;
			}

			void TakeAny( int i, int beside )
			{
				if ( found[i] >= 0 || isNamed[beside] || found[beside] < 0 ) return;

				for ( int place = 0; place < list._names.Length; place++ ) Take( i, place );
				if ( found[i] < 0 ) found[i] = found[beside];
			}
		}
	}

	/// <summary>Whether everything that's used has a name that finds what's at its place in a list, wherever that goes after.</summary>
	public bool AreNamedAsIn( TerrainMaterialNames list )
	{
		for ( int i = 0; i < Math.Min( Most, list._names.Length ); i++ )
		{
			// What's there may only not have loaded. A file that's been moved is found by its id, if a copy doesn't have that too
			var now = list._names[i];
			if ( !IsUsed( i ) || now.IsNone ) continue;
			if ( i >= _names.Length || !(now.HasBothOf( _names[i] ) || (now.HasIdOf( _names[i] ) && list._names.Count( now.HasIdOf ) == 1)) ) return false;
		}

		return true;
	}

	private bool IsUsed( int place ) => place < Most && (_used >> place & 1) != 0;

	/// <summary>Whether texels can have everything that's used, once these are in the places that <see cref="IndicesIn"/> gave.</summary>
	public bool CanBeAt( int[] indices ) => !indices.Index().Any( x => x.Item >= Most && IsUsed( x.Index ) );

	/// <summary>
	/// Renumber the materials that texels name. <paramref name="newIndices"/> has each old one's new index, or -1 where it was removed: ground
	/// painted with that shows what it was blended with, or the first material where there was nothing else. Throws if any would show one that
	/// texels can't have.
	/// </summary>
	public static uint[] Remap( ReadOnlySpan<uint> control, ReadOnlySpan<int> newIndices )
	{
		// Indices past the list have no material, so they stay as they are
		Span<int> map = stackalloc int[Most];
		for ( int i = 0; i < map.Length; i++ ) map[i] = i < newIndices.Length ? newIndices[i] : i;

		var result = new uint[control.Length];
		for ( int i = 0; i < control.Length; i++ )
		{
			var texel = new CompactTerrainMaterial( control[i] );
			int over = map[texel.OverlayTextureId];
			int under = map[texel.BaseTextureId];
			if ( over >= Most && texel.BlendFactor == 0 ) over = -1;
			if ( Math.Max( under, over ) >= Most ) throw new ArgumentException( $"Terrain can only be painted with its first {Most} materials" );

			if ( under < 0 )
			{
				under = texel.BlendFactor > 0 && over >= 0 ? over : 0;
				texel.BlendFactor = 0;
			}

			if ( over < 0 )
			{
				over = under;
				texel.BlendFactor = 0;
			}

			texel.BaseTextureId = (byte)under;
			texel.OverlayTextureId = (byte)over;
			result[i] = texel.Packed;
		}

		return result;
	}
}
