using Borealis.Vulkan;
using Borealis.Shaders;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Backend;

/// <summary>
/// Named constants, buffers, textures and dynamic combos for a <see cref="ShaderDrawer"/> draw. Names are
/// case-insensitive. Matrices use 16 floats in engine memory order (M11 through M44).
/// </summary>
public sealed class ShaderAttributes
{
	// A slot is live when its stamp matches the generation. The id list preserves insertion order.
	object[] slots = [];
	int[] stamps = [];
	int generation = 1;
	readonly List<int> set = new();
	readonly Dictionary<int, int> combos = new();

	object[] copies = [];
	int revision;

	// External arrays can change without advancing the version.
	int version;

	int comboChanges;
	bool external;

	ShaderAttributes under;

	/// <summary>Constants: a number, a vector or a matrix, as floats.</summary>
	public void Set( string name, params float[] value )
	{
		external = true;
		version++;
		Put( AttributeIds.Of( name ), value );
	}

	/// <summary>Stores a scalar in a reusable one-float array. Read the array before setting the same name again.</summary>
	public void Set( string name, float value ) => SetById( AttributeIds.Of( name ), value );

	internal void SetById( int id, float value )
	{
		var array = Owned( id, 1 );
		if ( array[0] == value ) return;
		array[0] = value;
		version++;
	}

	/// <summary>A two-component vector, kept as <see cref="Set(string, float)"/> keeps a number.</summary>
	public void Set( string name, float x, float y )
	{
		var array = Owned( AttributeIds.Of( name ), 2 );
		if ( array[0] == x && array[1] == y ) return;
		(array[0], array[1]) = (x, y);
		version++;
	}

	/// <summary>A three-component vector, kept as <see cref="Set(string, float)"/> keeps a number.</summary>
	public void Set( string name, float x, float y, float z )
	{
		var array = Owned( AttributeIds.Of( name ), 3 );
		if ( array[0] == x && array[1] == y && array[2] == z ) return;
		(array[0], array[1], array[2]) = (x, y, z);
		version++;
	}

	/// <summary>A four-component vector, kept as <see cref="Set(string, float)"/> keeps a number.</summary>
	public void Set( string name, float x, float y, float z, float w )
	{
		var array = Owned( AttributeIds.Of( name ), 4 );
		if ( array[0] == x && array[1] == y && array[2] == z && array[3] == w ) return;
		(array[0], array[1], array[2], array[3]) = (x, y, z, w);
		version++;
	}

	// Arrays of 1-4 floats this set owns, by component count and attribute id, reused for every set of the name
	readonly float[][][] owned = [[], [], [], []];

	bool Owns( int id, float[] array )
	{
		var arrays = owned[array.Length - 1];
		return id < arrays.Length && ReferenceEquals( arrays[id], array );
	}

	/// <summary>One to four floats under an <see cref="AttributeIds"/> id, kept as the vector setters keep them.</summary>
	internal void SetFloatsById( int id, ReadOnlySpan<float> values )
	{
		if ( values.Length is < 1 or > 4 ) throw new ArgumentOutOfRangeException( nameof( values ), "One to four floats" );
		var array = Owned( id, values.Length );
		if ( array.AsSpan().SequenceEqual( values ) ) return;
		values.CopyTo( array );
		version++;
	}

	float[] Owned( int id, int components )
	{
		ref var arrays = ref owned[components - 1];
		if ( id >= arrays.Length ) Array.Resize( ref arrays, Math.Max( Math.Max( arrays.Length * 2, 64 ), AttributeIds.Count ) );
		var array = arrays[id] ??= new float[components];
		Put( id, array );
		return array;
	}

	/// <summary>A structured or byte-address buffer.</summary>
	public void Set( string name, BufferHandle buffer ) => Put( AttributeIds.Of( name ), Box( bufferBoxes, buffer ) );

	/// <summary>A texture's default view. Sampled, it has to be in <see cref="ImageLayout.ShaderRead"/>.</summary>
	public void Set( string name, TextureHandle texture ) => Put( AttributeIds.Of( name ), Box( textureBoxes, texture ) );

	/// <summary>Another view of a texture: one mip, say. Its layout is the caller's to arrange.</summary>
	public void Set( string name, TextureViewHandle view ) => Put( AttributeIds.Of( name ), Box( viewBoxes, view ) );

	/// <summary>
	/// A texture a dispatch reaches by bindless index: sampled, <paramref name="mipCount"/> mips from
	/// <paramref name="firstMip"/> (0 for the rest); written, the one mip <paramref name="firstMip"/>. The dispatch puts those
	/// mips in the layout <paramref name="access"/> wants, and an integer constant of this name reads the slot of a view of
	/// exactly them (<see cref="BindlessTexture"/>). A dispatch that names mips it both reads and writes, or mips the texture
	/// doesn't have, is skipped with a warning. A dispatch that samples one texture and writes another by index needs this to tell
	/// them apart: a texture set with <see cref="Set(string, TextureHandle)"/> that the shader doesn't bind by name can only
	/// be guessed at from which bindless arrays the shader uses.
	/// </summary>
	public void SetBindless( string name, TextureHandle texture, BindlessAccess access, int firstMip = 0, int mipCount = 0 )
	{
		if ( firstMip < 0 || mipCount < 0 ) throw new ArgumentOutOfRangeException( firstMip < 0 ? nameof( firstMip ) : nameof( mipCount ) );
		Put( AttributeIds.Of( name ), Box( bindlessBoxes, new BindlessTexture( texture, access, firstMip, mipCount ) ) );
	}

	/// <summary>A constant buffer's bytes.</summary>
	public void SetData( string name, byte[] data ) => SetDataById( AttributeIds.Of( name ), data );

	internal void SetDataById( int id, byte[] data )
	{
		external = true;
		version++;
		Put( id, data );
	}

	/// <summary>A dynamic combo (<c>D_*</c>).</summary>
	public void SetCombo( string name, int value ) => SetComboById( AttributeIds.Of( name ), value );

	internal void SetComboById( int id, int value )
	{
		if ( combos.TryGetValue( id, out var current ) && current == value ) return;
		combos[id] = value;
		version++;
		comboChanges++;
	}

	/// <summary>A value of one of the kinds above under an <see cref="AttributeIds"/> id, for callers that keep the ids.</summary>
	internal void SetById( int id, object value )
	{
		version++;
		Put( id, value );
	}

	/// <inheritdoc cref="SetById(int, object)"/>
	internal void SetById( int id, TextureHandle texture ) => Put( id, Box( textureBoxes, texture ) );

	/// <inheritdoc cref="SetById(int, object)"/>
	internal void SetById( int id, TextureViewHandle view ) => Put( id, Box( viewBoxes, view ) );

	/// <inheritdoc cref="SetById(int, object)"/>
	internal void SetById( int id, BufferHandle buffer ) => Put( id, Box( bufferBoxes, buffer ) );

	// Reuse boxed handles across draws. Bound the caches so freed resources' handles can age out.
	readonly Dictionary<TextureHandle, object> textureBoxes = new();
	readonly Dictionary<TextureViewHandle, object> viewBoxes = new();
	readonly Dictionary<BufferHandle, object> bufferBoxes = new();
	readonly Dictionary<BindlessTexture, object> bindlessBoxes = new();

	static object Box<T>( Dictionary<T, object> boxes, T value ) where T : struct
	{
		if ( boxes.TryGetValue( value, out var boxed ) ) return boxed;
		if ( boxes.Count >= 4096 ) boxes.Clear();
		return boxes[value] = value;
	}

	/// <summary>The value set under a name, or null.</summary>
	public object Get( string name ) => Get( AttributeIds.Of( name ) );

	/// <summary>The value set under an <see cref="AttributeIds"/> id, or null.</summary>
	public object Get( int id ) => (uint)id < (uint)stamps.Length && stamps[id] == generation ? slots[id] : under?.Get( id );

	/// <summary>A combo's value, or null when it wasn't set.</summary>
	public int? GetCombo( string name ) => combos.Count == 0 && under is null ? null : GetCombo( AttributeIds.Of( name ) );

	internal int? GetCombo( int id ) => combos.Count != 0 && combos.TryGetValue( id, out var value ) ? value : under?.GetCombo( id );

	internal bool Own( int id ) => (uint)id < (uint)stamps.Length && stamps[id] == generation;

	/// <summary>
	/// An order-independent hash of effective attribute names. Clearing and refilling with the same names preserves it.
	/// </summary>
	internal int NamesSignature()
	{
		var signature = 0;
		foreach ( var id in set ) signature += Mix( id );
		if ( under is not null )
		{
			foreach ( var id in under.set )
			{
				if ( !Own( id ) ) signature += Mix( id );
			}
		}

		return signature;

		static int Mix( int id ) => (int)(((uint)id + 1) * 2654435761u ^ ((uint)id * 40503u));
	}

	/// <summary>
	/// Uses the supplied set for missing values and combos until <see cref="Clear"/>. It must have no underlying set
	/// and stay unchanged while in use.
	/// </summary>
	internal ShaderAttributes Under
	{
		get => under;
		set
		{
			if ( value?.under is not null ) throw new ArgumentException( "A set under another has none under it" );
			if ( ReferenceEquals( under, value ) ) return;
			under = value;
			version++;
			revision++;
		}
	}

	/// <summary>Every value set, by name, in the order first set: a foreach over it allocates nothing.</summary>
	public SetValues Values => new( this );

	/// <summary>The values of a <see cref="ShaderAttributes"/>, enumerated without allocating.</summary>
	public readonly struct SetValues( ShaderAttributes attributes ) : IEnumerable<KeyValuePair<string, object>>
	{
		/// <summary>An enumerator over the values, by name.</summary>
		public Enumerator GetEnumerator() => new( attributes );
		IEnumerator<KeyValuePair<string, object>> IEnumerable<KeyValuePair<string, object>>.GetEnumerator() => GetEnumerator();
		System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

		/// <summary>Goes through the values in the order first set, then those of the set under it that it doesn't replace.</summary>
		public struct Enumerator : IEnumerator<KeyValuePair<string, object>>
		{
			readonly ShaderAttributes attributes;
			ShaderAttributes current;
			int index;

			/// <summary>Before the first value of <paramref name="attributes"/>.</summary>
			public Enumerator( ShaderAttributes attributes )
			{
				this.attributes = current = attributes;
				index = -1;
			}

			/// <summary>The value and its name.</summary>
			public readonly KeyValuePair<string, object> Current => new( AttributeIds.NameOf( current.set[index] ), current.slots[current.set[index]] );
			readonly object System.Collections.IEnumerator.Current => Current;

			/// <summary>On to the next value.</summary>
			public bool MoveNext()
			{
				while ( true )
				{
					if ( ++index < current.set.Count )
					{
						if ( ReferenceEquals( current, attributes ) || !attributes.Own( current.set[index] ) ) return true;
						continue;
					}

					if ( !ReferenceEquals( current, attributes ) || attributes.under is null ) return false;
					current = attributes.under;
					index = -1;
				}
			}

			/// <summary>Back to before the first value.</summary>
			public void Reset()
			{
				index = -1;
				current = attributes;
			}

			/// <summary>Nothing to release.</summary>
			public readonly void Dispose() { }
		}
	}

	/// <summary>
	/// Snapshots combos and the first float of numeric attributes, including inherited values, for variant creation on
	/// a worker.
	/// </summary>
	internal ShaderAttributes VariantInputs()
	{
		var copy = new ShaderAttributes();
		if ( under is not null )
		{
			foreach ( var (id, value) in under.combos ) copy.combos[id] = value;
		}

		foreach ( var (id, value) in combos ) copy.combos[id] = value;
		foreach ( var (name, value) in Values )
		{
			if ( value is float[] { Length: > 0 } floats ) copy.Put( AttributeIds.Of( name ), new[] { floats[0] } );
		}

		return copy;
	}

	void Put( int id, object value )
	{
		if ( id >= stamps.Length )
		{
			var size = Math.Max( Math.Max( stamps.Length * 2, 64 ), AttributeIds.Count );
			Array.Resize( ref slots, size );
			Array.Resize( ref stamps, size );
		}

		if ( stamps[id] != generation )
		{
			stamps[id] = generation;
			set.Add( id );
			revision++;
			version++;
		}
		else if ( !ReferenceEquals( slots[id], value ) )
		{
			revision++;
			version++;
		}

		slots[id] = value;
	}

	/// <summary>
	/// Cache structure ids against the drawer and both layers' handle revisions. The combined <see cref="Revision"/> is
	/// a hash and can collide.
	/// </summary>
	internal long StructureId;
	int structureDrawer, structureRevision, structureUnderRevision;
	bool structureOver;

	internal bool HasStructureFrom( int drawer )
		=> structureDrawer == drawer && structureRevision == revision && structureOver == (under is not null) && (under is null || structureUnderRevision == under.revision);

	internal void KeepStructure( int drawer, long id )
		=> (StructureId, structureDrawer, structureRevision, structureOver, structureUnderRevision) = (id, drawer, revision, under is not null, under?.revision ?? 0);

	/// <summary>Moves on when a handle is added, replaced or cleared; numbers in owned arrays and combos don't move it.</summary>
	internal int Revision => under is null ? revision : HashCode.Combine( revision, under.revision, RuntimeHelpers.GetHashCode( under ) );

	// A single layer's structure revision is exact; the composite revision above is a hash.
	internal bool TryGetStructureRevision( out int value )
	{
		value = revision;
		return under is null && !external;
	}

	/// <summary>Moves on any set, replace or clear; equal versions mean equal values only while <see cref="Stable"/>.</summary>
	internal int Version => under is null ? version : HashCode.Combine( version, under.version, RuntimeHelpers.GetHashCode( under ) );

	/// <summary>Moves on any change to this set's own values and combos, whatever the set under it does.</summary>
	internal int OwnVersion => version;

	/// <summary><see cref="Version"/> without the combos' changes: equal while the values are, whatever the combos.</summary>
	internal int ValuesVersion => under is null ? version - comboChanges : HashCode.Combine( version - comboChanges, under.version - under.comboChanges, RuntimeHelpers.GetHashCode( under ) );

	/// <summary>False once a caller's own arrays are held: they may change in place.</summary>
	internal bool Stable => !external && (under?.Stable ?? true);

	/// <summary>Forget everything.</summary>
	public void Clear()
	{
		if ( set.Count > 0 || combos.Count > 0 || under is not null ) version++;
		if ( set.Count > 0 ) revision++;
		external = false;
		foreach ( var id in set ) slots[id] = null;
		set.Clear();
		combos.Clear();
		under = null;
		if ( ++generation == int.MaxValue )
		{
			Array.Clear( stamps );
			generation = 1;
		}
	}

	/// <summary>Same ids with the same values: numbers and bytes by content. Combos aren't compared.</summary>
	internal bool SameValues( ShaderAttributes other )
	{
		if ( EffectiveCount() != other.EffectiveCount() ) return false;
		foreach ( var id in set )
		{
			if ( !SameValue( slots[id], other.Get( id ) ) ) return false;
		}

		if ( under is not null )
		{
			foreach ( var id in under.set )
			{
				if ( !Own( id ) && !SameValue( under.slots[id], other.Get( id ) ) ) return false;
			}
		}

		return true;
	}

	// Adding or removing ids changes the structure revision. Changing the underlying set invalidates the count too.
	int effectiveCount = -1, effectiveRevision, effectiveUnderRevision;

	int EffectiveCount()
	{
		if ( under is null ) return set.Count;
		if ( effectiveCount >= 0 && effectiveRevision == revision && effectiveUnderRevision == under.revision ) return effectiveCount;

		var count = set.Count;
		foreach ( var id in under.set )
		{
			if ( !Own( id ) ) count++;
		}

		(effectiveCount, effectiveRevision, effectiveUnderRevision) = (count, revision, under.revision);
		return count;
	}

	// Exact type checks avoid array covariance checks in the per-value comparison.
	static bool IsFloats( object value ) => value is not null && value.GetType() == typeof( float[] );
	static bool IsBytes( object value ) => value is not null && value.GetType() == typeof( byte[] );

	static bool SameValue( object mine, object theirs )
	{
		if ( IsFloats( mine ) ) return IsFloats( theirs ) && Unsafe.As<float[]>( mine ).AsSpan().SequenceEqual( Unsafe.As<float[]>( theirs ) );
		if ( IsBytes( mine ) ) return IsBytes( theirs ) && Unsafe.As<byte[]>( mine ).AsSpan().SequenceEqual( Unsafe.As<byte[]>( theirs ) );
		return ReferenceEquals( mine, theirs ) || Equals( mine, theirs );
	}

	static int ShapeHash( int id, object value ) => HashCode.Combine( id, IsFloats( value ) ? 1 : IsBytes( value ) ? Unsafe.As<byte[]>( value ).Length : value is null ? 0 : value.GetHashCode() );

	/// <summary>Compact snapshot of the effective attribute ids and binding shapes.</summary>
	internal sealed class Structure
	{
		internal struct Entry
		{
			public int Id;
			public int Length;
			public object Shape;
		}

		internal Entry[] Entries = [];
		internal int Count;
	}

	static readonly object FloatsShape = new(), BytesShape = new();

	static Structure.Entry EntryOf( int id, object value )
	{
		if ( IsFloats( value ) ) return new Structure.Entry { Id = id, Shape = FloatsShape };
		if ( IsBytes( value ) ) return new Structure.Entry { Id = id, Length = Unsafe.As<byte[]>( value ).Length, Shape = BytesShape };
		return new Structure.Entry { Id = id, Shape = value };
	}

	/// <summary>Copies the effective binding shapes, reusing the destination's entry array when it fits.</summary>
	internal void CopyStructureTo( Structure structure )
	{
		var count = EffectiveCount();
		if ( structure.Entries.Length < count ) structure.Entries = new Structure.Entry[count];

		var entries = structure.Entries;
		var n = 0;
		foreach ( var id in set ) entries[n++] = EntryOf( id, slots[id] );
		if ( under is not null )
		{
			foreach ( var id in under.set )
			{
				if ( !Own( id ) ) entries[n++] = EntryOf( id, under.slots[id] );
			}
		}

		// Release handles left by the previous copy when reusing the array.
		if ( n < structure.Count ) Array.Clear( entries, n, structure.Count - n );
		structure.Count = n;
	}

	bool Holds( int id ) => Own( id ) || under is not null && under.Own( id );

	/// <summary>Matches ids and handles, numbers by kind, and bytes by length. Combos are ignored.</summary>
	internal bool SameStructure( Structure structure )
	{
		if ( EffectiveCount() != structure.Count ) return false;

		var entries = structure.Entries;
		for ( int i = 0; i < structure.Count; i++ )
		{
			ref readonly var entry = ref entries[i];
			var mine = Get( entry.Id );
			if ( ReferenceEquals( entry.Shape, FloatsShape ) )
			{
				if ( !IsFloats( mine ) ) return false;
			}
			else if ( ReferenceEquals( entry.Shape, BytesShape ) )
			{
				if ( !IsBytes( mine ) || Unsafe.As<byte[]>( mine ).Length != entry.Length ) return false;
			}
			else if ( entry.Shape is null )
			{
				// Get also returns null for an unset id.
				if ( mine is not null || !Holds( entry.Id ) ) return false;
			}
			else if ( !ReferenceEquals( entry.Shape, mine ) && !entry.Shape.Equals( mine ) ) return false;
		}

		return true;
	}

	/// <summary>Order-independent hash of the ids and values compared by <see cref="SameStructure"/>.</summary>
	internal int StructureHash()
	{
		var hash = 0;
		foreach ( var id in set ) hash += ShapeHash( id, slots[id] );
		if ( under is not null )
		{
			foreach ( var id in under.set )
			{
				if ( !Own( id ) ) hash += ShapeHash( id, under.slots[id] );
			}
		}

		return hash;
	}

	/// <summary>Copies <paramref name="other"/>'s values (not combos) into arrays this set owns, so a warm copy allocates nothing.</summary>
	internal void CopyValuesFrom( ShaderAttributes other )
	{
		Clear();
		if ( other.under is not null ) CopyOwnValuesFrom( other.under );
		CopyOwnValuesFrom( other );
	}

	void CopyOwnValuesFrom( ShaderAttributes other )
	{
		foreach ( var id in other.set )
		{
			if ( id >= copies.Length ) Array.Resize( ref copies, Math.Max( Math.Max( copies.Length * 2, 64 ), AttributeIds.Count ) );
			var value = other.slots[id];
			if ( IsFloats( value ) )
			{
				var floats = Unsafe.As<float[]>( value );
				var floatCopy = IsFloats( copies[id] ) ? Unsafe.As<float[]>( copies[id] ) : null;
				if ( floatCopy is null || floatCopy.Length != floats.Length ) copies[id] = floatCopy = new float[floats.Length];
				floats.CopyTo( floatCopy, 0 );
				value = floatCopy;
			}
			else if ( IsBytes( value ) )
			{
				var bytes = Unsafe.As<byte[]>( value );
				var byteCopy = IsBytes( copies[id] ) ? Unsafe.As<byte[]>( copies[id] ) : null;
				if ( byteCopy is null || byteCopy.Length != bytes.Length ) copies[id] = byteCopy = new byte[bytes.Length];
				bytes.CopyTo( byteCopy, 0 );
				value = byteCopy;
			}

			Put( id, value );
		}
	}

	/// <summary>
	/// Shares attribute values and copies combo integers, replacing matching names. Keep shared arrays unchanged.
	/// </summary>
	internal void CopyFrom( ShaderAttributes other )
	{
		if ( other.under is not null ) CopyFrom( other.under );
		external |= other.external;
		foreach ( var id in other.set ) Put( id, other.slots[id] );
		foreach ( var (id, value) in other.combos ) SetComboById( id, value );
	}

	/// <summary>Add <paramref name="other"/>'s values and combos, replacing any of the same name.</summary>
	public void Merge( ShaderAttributes other )
	{
		if ( other.under is not null ) Merge( other.under );
		external |= other.external;

		// Arrays the other set reuses for its numbers are copied: setting them there again mustn't change this set
		foreach ( var id in other.set ) Put( id, other.slots[id] is float[] { Length: >= 1 and <= 4 } floats && other.Owns( id, floats ) ? (float[])floats.Clone() : other.slots[id] );
		foreach ( var (id, value) in other.combos ) SetComboById( id, value );
	}

	internal string ComboKey( ShaderFile shader )
	{
		var info = ShaderInfo.Of( shader );
		var key = new System.Text.StringBuilder();
		for ( int i = 0; i < info.ComboIds.Length; i++ )
		{
			if ( GetCombo( info.ComboIds[i] ) is int value && value != 0 ) key.Append( info.ComboNames[i] ).Append( '=' ).Append( value ).Append( ';' );
		}

		return key.ToString();
	}

	/// <summary>
	/// Packs up to eight byte-sized dynamic combo values into a key. Returns false when the caller needs
	/// <see cref="ComboKey"/>.
	/// </summary>
	internal bool ComboBits( ShaderFile shader, out ulong bits ) => ComboBits( shader, out bits, out var more ) && more == 0 && ShaderInfo.Of( shader ).ComboIds.Length <= 8;

	/// <summary>As <see cref="ComboBits(ShaderFile, out ulong)"/> for up to sixteen combos: the first eight in <paramref name="bits"/>, the rest in <paramref name="more"/>.</summary>
	internal bool ComboBits( ShaderFile shader, out ulong bits, out ulong more )
	{
		bits = more = 0;
		var ids = ShaderInfo.Of( shader ).ComboIds;
		if ( ids.Length > 16 ) return false;
		if ( combos.Count == 0 && under is null ) return true;

		for ( int i = 0; i < ids.Length; i++ )
		{
			var value = GetCombo( ids[i] ) ?? 0;
			if ( (uint)value > byte.MaxValue ) return false;
			if ( i < 8 ) bits |= (ulong)value << (i * 8);
			else more |= (ulong)value << ((i - 8) * 8);
		}

		return true;
	}
}

/// <summary>Cache dynamic combo and specialization attribute ids per shader.</summary>
internal sealed class ShaderInfo
{
	public ShaderFile Shader;
	public int[] ComboIds;
	public string[] ComboNames;

	/// <summary>
	/// The attributes its specialization constants take: its compiled programs', and those its module's stages were found to
	/// read (<see cref="Widen"/>), which a module-only shader's file can't say until they compile.
	/// </summary>
	public int[] SpecializationIds;

	/// <summary>Add the attributes a variant's making asked for (its module's specialization slots'); whether any was new.</summary>
	public bool Widen( List<string> asked )
	{
		lock ( this )
		{
			var ids = SpecializationIds;
			List<int> added = null;
			foreach ( var name in asked )
			{
				var id = AttributeIds.Of( name );
				if ( Array.IndexOf( ids, id ) < 0 && added?.Contains( id ) != true ) (added ??= new()).Add( id );
			}

			if ( added is null ) return false;
			Volatile.Write( ref SpecializationIds, [.. ids, .. added] );
			return true;
		}
	}

	static readonly ConditionalWeakTable<ShaderFile, ShaderInfo> table = new();
	static readonly ShaderInfo[] recent = new ShaderInfo[4];
	static int next;

	public static ShaderInfo Of( ShaderFile shader )
	{
		var ring = recent;
		for ( int i = 0; i < ring.Length; i++ )
		{
			var info = ring[i];
			if ( info is not null && ReferenceEquals( info.Shader, shader ) ) return info;
		}

		var made = table.GetValue( shader, static s => new ShaderInfo( s ) );
		ring[System.Threading.Interlocked.Increment( ref next ) & 3] = made;
		return made;
	}

	ShaderInfo( ShaderFile shader )
	{
		Shader = shader;
		ReadOnlySpan<ShaderProgramType> types = [ShaderProgramType.Vertex, ShaderProgramType.Pixel, ShaderProgramType.Compute];
		var names = new List<string>();
		foreach ( var type in types )
		{
			if ( shader[type] is { } program ) names.AddRange( program.DynamicCombos.Select( c => c.Name ) );
		}

		ComboNames = [.. names];
		ComboIds = [.. names.Select( AttributeIds.Of )];
		SpecializationIds = [.. types.ToArray()
			.SelectMany( t => shader[t]?.Variables ?? [] )
			.Where( v => v.Register == RegisterType.Specialization && v.Source == VariableSource.Attribute && !string.IsNullOrEmpty( v.Attribute ) )
			.Select( v => v.Attribute ).Distinct( StringComparer.Ordinal ).Select( AttributeIds.Of )];
	}
}

/// <summary>
/// One field of a vertex stream, matched to shader inputs by semantic and index as native's input layouts are.
/// </summary>
public readonly record struct VertexField( VertexSemantic Semantic, int Index, VertexFormat Format, int Offset );

/// <summary>
/// The layout of a vertex stream a <see cref="ShaderDrawer"/> draw reads. Inputs it has no field for read the default
/// stream. Pipelines are cached per layout object, so keep one instance per layout.
/// </summary>
public sealed class VertexStreamLayout( int stride, params VertexField[] fields )
{
	/// <summary>Bytes per vertex.</summary>
	public int Stride { get; } = stride;

	/// <summary>Its fields.</summary>
	public IReadOnlyList<VertexField> Fields { get; } = fields;

	/// <summary>
	/// The engine's <c>Vertex</c> (76 bytes): position, colour (bytes), normal, two uvs and a tangent. What
	/// <c>Graphics.DrawQuad</c> draws.
	/// </summary>
	public static VertexStreamLayout EngineVertex { get; } = new( 76,
		new( VertexSemantic.Position, 0, VertexFormat.Float3, 0 ),
		new( VertexSemantic.Color, 0, VertexFormat.UByte4Norm, 12 ),
		new( VertexSemantic.Normal, 0, VertexFormat.Float3, 16 ),
		new( VertexSemantic.TexCoord, 0, VertexFormat.Float4, 28 ),
		new( VertexSemantic.TexCoord, 1, VertexFormat.Float4, 44 ),
		new( VertexSemantic.Tangent, 0, VertexFormat.Float4, 60 ) );

	internal VertexField? Find( in VertexInput input ) => Find( input.Semantic, input.SemanticIndex );

	internal VertexField? Find( VertexSemantic semantic, int index )
	{
		foreach ( var field in Fields )
		{
			if ( field.Semantic == semantic && field.Index == index ) return field;
		}

		return null;
	}
}

/// <summary>
/// What a <see cref="ShaderDrawer"/> draw reads and how many: vertices of <see cref="Layout"/> from a buffer (or none, every
/// input reading the default stream), indices from a buffer or none, and the counts either here or in an indirect
/// arguments buffer, as the engine's <c>Graphics.Draw</c>, <c>DrawIndexed</c> and their indirect forms take them.
/// </summary>
public struct GeometryDraw
{
	/// <summary>The vertex buffer, read from <see cref="VertexOffset"/> bytes; none reads the default stream.</summary>
	public BufferHandle Vertices;

	/// <summary>Bytes into <see cref="Vertices"/> its vertex 0 is.</summary>
	public long VertexOffset;

	/// <summary>The vertices' layout; needed with <see cref="Vertices"/>.</summary>
	public VertexStreamLayout Layout;

	/// <summary>The index buffer, read from <see cref="IndexOffset"/> bytes; none draws vertices in order.</summary>
	public BufferHandle Indices;

	/// <summary>Bytes into <see cref="Indices"/> its index 0 is.</summary>
	public long IndexOffset;

	/// <summary>16- or 32-bit indices.</summary>
	public IndexFormat IndexFormat;

	/// <summary>What the vertices make.</summary>
	public PrimitiveTopology Topology;

	/// <summary>Vertices (or indices) per instance, from <see cref="First"/>.</summary>
	public int Count;

	/// <summary>The first vertex, or index.</summary>
	public int First;

	/// <summary>Added to each index.</summary>
	public int BaseVertex;

	/// <summary>Instances; 0 draws one.</summary>
	public int Instances;

	/// <summary>
	/// Arguments the counts are read from instead (four 32-bit values a draw, five indexed), <see cref="Stride"/> bytes
	/// apart from <see cref="ArgumentsOffset"/>, <see cref="DrawCount"/> of them.
	/// </summary>
	public BufferHandle Arguments;

	/// <summary>Bytes into <see cref="Arguments"/> the first draw's are.</summary>
	public long ArgumentsOffset;

	/// <summary>Draws read from <see cref="Arguments"/>.</summary>
	public int DrawCount;

	/// <summary>Bytes between draws' arguments; 0 packs them.</summary>
	public int Stride;
}

/// <summary>
/// Draws and dispatches compiled shaders using named render attributes. Draws without a vertex stream read default
/// vertex values.
/// Material objects cache pipelines and descriptor sets, sharing the device's cache when available. Draws bind by
/// reflection when material objects are disabled or the frame's pass constants are full.
/// </summary>
public sealed partial class ShaderDrawer : IDisposable
{
	readonly Device gpu;

	readonly IShaderDrawerHost host;
	internal IGeometryDrawer GeometryDrawer { get; set; }
	internal void TextureTransition( CommandList list, TextureHandle texture, ImageLayout layout, bool barrier ) => host?.TextureTransition( list, texture, layout, barrier );

	/// <summary>Draws geometry through the host's shader system.</summary>
	public bool DrawSurface( CommandList list, IGeometryShader material, ShaderAttributes attributes, Format color, Format depth, int samples, in GeometryDraw draw, System.Numerics.Vector4 viewport, string mode = null )
		=> GeometryDrawer?.Draw( list, material, attributes, color, depth, samples, draw, viewport, mode ) ?? false;

	/// <summary>Whether a host geometry shader reads its instance index; true when unknown.</summary>
	public bool SurfaceReadsInstanceIndex( IGeometryShader material, ShaderAttributes attributes, Format color, string mode = null )
		=> GeometryDrawer?.ReadsInstanceIndex( material, attributes, color, mode ) ?? true;

	readonly ShaderLibrary shaders;
	readonly ShaderDefaults defaults;
	// Lookup accelerators only: ShaderLibrary owns the variants. Bound these so old shaders and combinations fall out.
	const int MaxCachedVariants = 4096;
	readonly Dictionary<(ShaderFile Shader, string Mode, string Combos, FeatureKey Features, ulong Specialization), ShaderVariant> variants = new();

	// Packed combo keys avoid constructing strings on the draw path.
	readonly Dictionary<(ShaderFile Shader, string Mode, FeatureKey Features, ulong Combos, ulong More, ulong Specialization), ShaderVariant> packedVariants = new( new PackedKeyComparer() );

	// Compared without hashing the mode name: a variant is looked up every draw
	sealed class PackedKeyComparer : IEqualityComparer<(ShaderFile Shader, string Mode, FeatureKey Features, ulong Combos, ulong More, ulong Specialization)>
	{
		public bool Equals( (ShaderFile Shader, string Mode, FeatureKey Features, ulong Combos, ulong More, ulong Specialization) a, (ShaderFile Shader, string Mode, FeatureKey Features, ulong Combos, ulong More, ulong Specialization) b )
			=> ReferenceEquals( a.Shader, b.Shader ) && a.Combos == b.Combos && a.More == b.More && a.Specialization == b.Specialization
				&& EqualityComparer<FeatureKey>.Default.Equals( a.Features, b.Features ) && string.Equals( a.Mode, b.Mode );

		public int GetHashCode( (ShaderFile Shader, string Mode, FeatureKey Features, ulong Combos, ulong More, ulong Specialization) key )
			=> HashCode.Combine( RuntimeHelpers.GetHashCode( key.Shader ), key.Features, key.Combos, key.More, key.Specialization );
	}
	// An eight-element tuple can box its nested tuple during hashing and equality.
	readonly record struct PipelineKey( ShaderVariant Variant, Format Color, Format Depth, int Samples, VertexStreamLayout Layout, PrimitiveTopology Topology, bool Ids, int Tools, bool Redrawn, int Stencil );
	readonly Dictionary<PipelineKey, PipelineHandle> pipelines = new();

	/// <summary>
	/// The tools pass colour draws take (tools views): a custom object in a debug view's colour layer draws with
	/// its own vertex stage and the engine's tools view pixel stage (the host).
	/// </summary>
	internal int ToolsPass { get; set; }

	/// <summary>The depth prepass's overlay stencil override for custom objects.</summary>
	internal int OverlayStencil { get; set; }
	internal bool WritesStencil => host?.StencilWritesDepth( OverlayStencil ) ?? false;
	internal bool ReadsStencil => host?.StencilReadsDepth( OverlayStencil ) ?? false;

	readonly Dictionary<ShaderVariant, PipelineHandle> computePipelines = new();
	MaterialObjectCache cache;
	readonly bool ownsCache;
	readonly AttributeBindings bindings;

	/// <summary>
	/// A drawer over a shader library and the placeholders bound for anything a draw doesn't set, with material objects
	/// of its own.
	/// </summary>
	public ShaderDrawer( Device gpu, ShaderLibrary shaders, ShaderDefaults defaults )
	{
		this.gpu = gpu;
		this.shaders = shaders;
		this.defaults = defaults;
		ownsCache = true;
		bindings = new AttributeBindings( this );
	}

	/// <summary>
	/// A drawer using <paramref name="device"/>'s shaders and placeholders. It owns its material objects unless the
	/// host supplies a shared cache while configuring the drawer.
	/// </summary>
	public ShaderDrawer( IShaderDrawerHost device )
	{
		host = device;
		gpu = device.Gpu;
		shaders = device.Shaders;
		defaults = device.Defaults;
		device.ConfigureDrawer( this );
		// Hosts without a shared cache use the same lazy, drawer-owned cache as standalone drawing.
		ownsCache = cache is null;
		bindings = new AttributeBindings( this );
	}

	/// <summary>The library shaders come from.</summary>
	public ShaderLibrary Shaders => shaders;

	/// <summary>
	/// Bind through material objects (the default). Off binds by reflection every draw: a transient set per draw, written
	/// from scratch.
	/// </summary>
	public bool MaterialObjects { get; set; } = true;

	/// <summary>
	/// Checks reflected bindings when a variant first uses an attribute set. Defaults to
	/// <see cref="CheckBindingsByDefault"/> at construction.
	/// </summary>
	public bool CheckBindings { get; set; } = CheckBindingsByDefault;

	/// <summary>Default binding-check setting for new drawers. The engine enables it in development builds.</summary>
	public static bool CheckBindingsByDefault { get; set; }

	/// <summary>The binding checks (<see cref="CheckBindings"/>), and where they report.</summary>
	public BindingChecks Checks => checks ??= new BindingChecks( gpu ) { Report = BindingChecks.DefaultReport };

	BindingChecks checks;

	internal void ShareMaterialCache( MaterialObjectCache shared ) => cache = shared;

	MaterialObjectCache Cache => cache ??= new MaterialObjectCache( gpu, defaults );

	/// <summary>Material objects created, descriptor sets written and descriptor sets currently held.</summary>
	public (int Objects, int SetsWritten, int SetsHeld) MaterialObjectStats => cache is null ? default : (cache.Count, cache.SetsWritten, cache.SetCount);

	/// <summary>Times its material objects resolved what its draws bind (<see cref="MaterialObjectCache.Resolves"/>), for tests.</summary>
	internal long MaterialObjectResolves => cache?.Resolves ?? 0;

	/// <summary>
	/// Per-instance stream for <c>TEXCOORD13</c>, with a byte offset. Shaders use these ids to index
	/// <c>g_TransformBuffer</c>. An unset stream uses the default vertex data.
	/// </summary>
	public (BufferHandle Buffer, long Offset) InstanceIds { get; set; }

	/// <summary>
	/// Supplies variant features, constants and textures for draws of the material's shader. Other shaders use their
	/// defaults.
	/// </summary>
	internal IDrawingMaterial Material { get; set; }

	IDrawingMaterial MaterialOf( ShaderFile shader ) => Material is { } material && ReferenceEquals( material.Shader, shader ) ? material : null;

	// A material's texture bindings by layout, pass slot and set, for one version of it: its textures change only with the version
	sealed class MaterialTextures
	{
		public IDrawingMaterial Material;
		public int Version = -1;
		public readonly MaterialLayout[] Layouts = new MaterialLayout[4];
		public readonly Binding?[][][] Sets = new Binding?[4][][];
		public int NextLayout;
		public readonly Dictionary<MaterialLayout, Binding?[][]> ByLayout = new( ReferenceEqualityComparer.Instance );
	}

	readonly ConditionalWeakTable<IDrawingMaterial, MaterialTextures> materialTextures = new();

	readonly MaterialTextures[] recentTextures = new MaterialTextures[4];
	int recentTexturesNext;

	// The material's texture for a variable when ready and the expected shape; kept per pass slot of the layout
	Binding MaterialTexture( IDrawingMaterial material, in ShaderResource resource, MaterialLayout layout, int set, int slot )
	{
		if ( layout is null ) return FindMaterialTexture( material, resource );

		MaterialTextures textures = null;
		foreach ( var recent in recentTextures )
		{
			if ( recent is not null && ReferenceEquals( recent.Material, material ) ) { textures = recent; break; }
		}

		if ( textures is null )
		{
			textures = materialTextures.GetValue( material, static m => new MaterialTextures { Material = m } );
			recentTextures[recentTexturesNext] = textures;
			recentTexturesNext = (recentTexturesNext + 1) & 3;
		}

		var version = material.Version;
		if ( textures.Version != version )
		{
			textures.ByLayout.Clear();
			Array.Clear( textures.Layouts );
			textures.Version = version;
		}

		Binding?[][] sets = null;
		for ( int i = 0; i < textures.Layouts.Length; i++ )
		{
			if ( ReferenceEquals( textures.Layouts[i], layout ) ) { sets = textures.Sets[i]; break; }
		}

		if ( sets is null )
		{
			if ( !textures.ByLayout.TryGetValue( layout, out sets ) ) textures.ByLayout[layout] = sets = new Binding?[ShaderAbi.BindlessSet][];
			var next = textures.NextLayout;
			(textures.Layouts[next], textures.Sets[next]) = (layout, sets);
			textures.NextLayout = (next + 1) & 3;
		}

		var held = sets[set] ??= new Binding?[layout.PassSlots[set].Length];
		if ( held[slot] is { } found ) return found;

		var binding = FindMaterialTexture( material, resource );
		held[slot] = binding;
		return binding;
	}

	Binding FindMaterialTexture( IDrawingMaterial material, in ShaderResource resource )
		=> material.TextureBinding( gpu, defaults, resource, immediate: true );

	// Material objects key their pipelines by layout object: a layout with instance ids is another one, so it has a key of its own
	readonly ConditionalWeakTable<VertexStreamLayout, object> idsLayouts = new();
	readonly object noLayoutIds = new();

	object LayoutKey( VertexStreamLayout layout, bool ids )
	{
		if ( !ids ) return layout;
		if ( layout is null ) return noLayoutIds;
		return idsLayouts.GetValue( layout, static _ => new() );
	}

	static bool IsInstanceId( in VertexInput input ) => input.Semantic == VertexSemantic.TexCoord && input.SemanticIndex == 13;

	// Whether a draw of the variant reads the lent instance ids. One that expands primitives reads the first id for every
	// primitive (its instances are primitives): one object's draw, as native binds one transform slot for it
	bool ReadsInstanceIds( ShaderVariant variant )
	{
		if ( !InstanceIds.Buffer.IsValid ) return false;

		// Indexing avoids boxing the list's enumerator on each draw.
		var inputs = variant.VertexInputs;
		for ( int i = 0; i < inputs.Count; i++ )
		{
			if ( IsInstanceId( inputs[i] ) ) return true;
		}

		return false;
	}

	/// <summary>Counts draws that used reflection because the frame's pass constants were full.</summary>
	public int Fallbacks { get; private set; }

	/// <summary>Releases this drawer's own material objects and retires its pipelines after submitted GPU work completes.</summary>
	public void Dispose()
	{
		// Wait for variant and stand-in workers before releasing their GPU resources.
		foreach ( var making in makingVariants.Values.Concat( retiredVariants ).Cast<Task>().Concat( standIns.Values ).Concat( retiredStandIns ) )
		{
			try
			{
				making.Wait();
			}
			catch ( AggregateException )
			{
			}
		}

		makingVariants.Clear();
		retiredVariants.Clear();
		standIns.Clear();
		retiredStandIns.Clear();
		foreach ( var pipeline in pipelines.Values ) gpu.Destroy( pipeline );
		pipelines.Clear();
		foreach ( var pipeline in computePipelines.Values ) gpu.Destroy( pipeline );
		computePipelines.Clear();
		computeObjects.Clear();
		variants.Clear();
		packedVariants.Clear();
		featureKeys.Clear();
		idsLayouts.Clear();
		ReleasePass();
		if ( !ownsCache ) cache?.ReleaseSlot( bindings.Slot );
		bindings.Slot = -1;
		if ( ownsCache ) cache?.Dispose();
		cache = null;
	}

	// Last lookups' variants: a draw asks twice (scope depth, then binds)
	struct VariantMemo
	{
		public ShaderFile Shader;
		public string Mode;
		public ShaderAttributes Attributes;
		public int Version;
		public IDrawingMaterial Material;
		public int MaterialVersion;
		public ShaderVariant Found;
	}

	const int VariantMemos = 256;
	readonly VariantMemo[] variantMemo = new VariantMemo[VariantMemos];

	// A file edit can replace stages without replacing the ShaderFile. Invalidate variant lookups on generation
	// changes.
	long variantsGeneration = -1;

	void ForgetVariantsIfFilesChanged()
	{
		var generation = shaders.FilesGeneration;
		if ( generation == variantsGeneration ) return;
		variantsGeneration = generation;
		variants.Clear();
		packedVariants.Clear();
		// Retired workers can still create device modules. Dispose waits for them.
		retiredVariants.RemoveAll( t => t.IsCompleted );
		foreach ( var making in makingVariants.Values )
		{
			if ( !making.IsCompleted ) retiredVariants.Add( making );
		}

		makingVariants.Clear();
		waitedVariants.Clear();
		retiredStandIns.RemoveAll( t => t.IsCompleted );
		retiredStandIns.AddRange( standIns.Values.Where( t => !t.IsCompleted ) );
		standIns.Clear();
		Array.Clear( variantMemo );
	}

	readonly List<Task<(ShaderVariant Variant, bool Pending, List<string> Asked)>> retiredVariants = new();

	/// <summary>
	/// The shader's variant for its first mode (or <paramref name="mode"/>) and the attributes' dynamic combos, made here if
	/// it isn't made yet; one a worker is making for a draw (<see cref="MakeVariantsAside"/>) is waited for.
	/// </summary>
	public ShaderVariant Variant( ShaderFile shader, ShaderAttributes attributes, string mode = null )
	{
		var found = VariantOrAside( shader, attributes, mode, aside: false );
		return found is null && pendingAside ? WaitForVariant( shader, attributes, mode ) : found;
	}

	/// <summary>
	/// As <see cref="Variant"/>; with <paramref name="aside"/>, for a draw redrawn every frame, one not made yet is made on a
	/// worker (<see cref="MakeVariantsAside"/>) and null returned meanwhile, so the draw can draw with its stand-in and else
	/// waits for it (<see cref="WaitForVariant"/>).
	/// </summary>
	internal ShaderVariant VariantOrAside( ShaderFile shader, ShaderAttributes attributes, string mode, bool aside )
	{
		pendingVariant = false;
		pendingAside = false;
		asking = aside;
		ForgetVariantsIfFilesChanged();
		mode ??= shader.Modes[0].Name;
		var material = MaterialOf( shader );
		var materialVersion = material?.Version ?? 0;
		var version = attributes.Version;
		var stable = attributes.Stable;
		pendingVariant = false;

		var slot = (RuntimeHelpers.GetHashCode( (object)material ?? shader ) + RuntimeHelpers.GetHashCode( attributes ) * 31 + version) & (VariantMemos - 1);
		if ( stable )
		{
			ref readonly var memo = ref variantMemo[slot];
			if ( ReferenceEquals( memo.Attributes, attributes ) && memo.Version == version && ReferenceEquals( memo.Shader, shader ) && ReferenceEquals( memo.Material, material ) && memo.MaterialVersion == materialVersion && (ReferenceEquals( memo.Mode, mode ) || memo.Mode == mode) ) return memo.Found;
		}

		var found = FindVariant( shader, attributes, mode, material?.Features ?? [] );

		// Not while its module compiles: it changes when that's done
		if ( stable && found is not null && !pendingVariant )
		{
			variantMemo[slot] = new VariantMemo { Shader = shader, Mode = mode, Attributes = attributes, Version = version, Material = material, MaterialVersion = materialVersion, Found = found };
		}

		return found;
	}

	ShaderVariant FindVariant( ShaderFile shader, ShaderAttributes attributes, string mode, int[] features )
	{
		var specialization = SpecializationKey( shader, attributes );
		var featureKey = features.Length == 0 ? null : featureKeys.GetValue( features, static f => new FeatureKey( f ) );
		if ( attributes.ComboBits( shader, out var bits, out var more ) )
		{
			var packed = (shader, mode, featureKey, bits, more, specialization);
			if ( packedVariants.TryGetValue( packed, out var found ) ) return found;
			found = VariantByName( shader, attributes, mode, featureKey, specialization );
			if ( found is not null && !pendingVariant && !staleKey )
			{
				if ( packedVariants.Count >= MaxCachedVariants ) packedVariants.Clear();
				packedVariants[packed] = found;
			}
			return found;
		}

		return VariantByName( shader, attributes, mode, featureKey, specialization );
	}

	/// <summary>The values of the shader's specialization attributes in <paramref name="attributes"/>, as one key.</summary>
	ulong SpecializationKey( ShaderFile shader, ShaderAttributes attributes )
	{
		var ids = Volatile.Read( ref ShaderInfo.Of( shader ).SpecializationIds );

		ulong key = 0;
		foreach ( var id in ids ) key = key * 1000003 + (uint)(attributes.Get( id ) is float[] { Length: > 0 } f ? (int)f[0] : 0) + 1;
		return key;
	}

	// Feature arrays are immutable once published: cache their hash, but compare values across materials and reloads.
	readonly ConditionalWeakTable<int[], FeatureKey> featureKeys = new();

	sealed class FeatureKey : IEquatable<FeatureKey>
	{
		public readonly int[] Values;
		readonly int hash;

		public FeatureKey( int[] values )
		{
			Values = values;
			var code = new HashCode();
			foreach ( var value in values ) code.Add( value );
			hash = code.ToHashCode();
		}

		public bool Equals( FeatureKey other ) => ReferenceEquals( this, other )
			|| (other is not null && hash == other.hash && Values.AsSpan().SequenceEqual( other.Values ));

		public override bool Equals( object obj ) => Equals( obj as FeatureKey );
		public override int GetHashCode() => hash;
	}

	bool pendingVariant;

	// The last variant asked for is being made on a worker (MadeAside), under this key; and whether the ask may make it there
	bool pendingAside, asking;
	(ShaderFile, string, string, FeatureKey, ulong) pendingAsideKey;

	/// <summary>Variants a draw or dispatch waited for while a worker made them (<see cref="WaitForVariant"/>).</summary>
	public long VariantWaits { get; private set; }

	/// <summary>
	/// The variant the last ask found a worker making (<see cref="VariantOrAside"/>): waits for the worker, then asks again.
	/// </summary>
	ShaderVariant WaitForVariant( ShaderFile shader, ShaderAttributes attributes, string mode )
	{
		if ( makingVariants.TryGetValue( pendingAsideKey, out var making ) && !making.IsCompleted )
		{
			VariantWaits++;
			// A failed worker build is made again on this thread, which reports it
			try { making.Wait(); }
			catch ( AggregateException ) { }
		}

		return VariantOrAside( shader, attributes, mode, aside: true );
	}

	// The last variant made was asked for under a key that didn't yet read every attribute its module specializes on: not
	// kept under it (ShaderInfo.Widen)
	bool staleKey;

	/// <summary>Indicates that the last variant, its module or a recurring dispatch's pipeline is still building.</summary>
	public bool VariantPending => pendingVariant;

	ShaderVariant VariantByName( ShaderFile shader, ShaderAttributes attributes, string mode, FeatureKey features, ulong specialization )
	{
		pendingVariant = false;
		staleKey = false;
		var combos = attributes.ComboKey( shader );
		var key = (shader, mode, combos, features, specialization);
		if ( variants.TryGetValue( key, out var variant ) ) return variant;
		// One made ahead (the engine's own shaders') is asked for here: its stages are compiled, or compile in the background
		if ( asking && MakeVariantsAside && (host?.RedrawnEveryFrame ?? false) && !waitedVariants.Contains( key ) && !shaders.IsMadeAhead( shader ) && MadeAside( key, shader, attributes, mode, features, out variant ) ) return variant;

		// Not kept while its module compiles: its programs draw until then. Nor under a key that didn't read every attribute
		// its module specializes on (a module-only shader's, the first time): the next ask keys it by them
		List<string> asked = null;
		variant = shaders.Variant( shader, mode, features?.Values ?? [], attributes.GetCombo, name =>
		{
			(asked ??= new()).Add( name );
			return attributes.Get( name ) is float[] { Length: > 0 } f ? (int)f[0] : null;
		}, false, out var pending );
		pendingVariant = pending;
		staleKey = KeyIsStale( shader, attributes, specialization, asked );
		if ( !pending && !staleKey )
		{
			if ( variants.Count >= MaxCachedVariants ) variants.Clear();
			variants[key] = variant;
		}
		return variant;
	}

	// Whether the attributes a variant's making asked for widen the shader's specialization attributes past those the key it
	// was asked for under read
	bool KeyIsStale( ShaderFile shader, ShaderAttributes attributes, ulong specialization, List<string> asked )
	{
		if ( asked is not null ) ShaderInfo.Of( shader ).Widen( asked );
		return SpecializationKey( shader, attributes ) != specialization;
	}

	/// <summary>
	/// Builds missing variants for draws redrawn every frame on a worker: a draw draws with its stand-in meanwhile when that
	/// can draw at once, and else waits for it. Other draws and dispatches make theirs where asked.
	/// </summary>
	public static bool MakeVariantsAside { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_VARIANTS_ASIDE" ) != "0";

	// Retry variants whose module is compiling on the recording thread so its compiled programs can draw in the
	// meantime.
	readonly Dictionary<(ShaderFile, string, string, FeatureKey, ulong), Task<(ShaderVariant Variant, bool Pending, List<string> Asked)>> makingVariants = new();

	// Variants whose worker build failed: asked for on the recording thread from then on, which reports the failure
	readonly HashSet<(ShaderFile, string, string, FeatureKey, ulong)> waitedVariants = new();

	/// <summary>Variants a worker is still making for draws redrawn every frame, for tests.</summary>
	internal int VariantsBeingMadeAside => makingVariants.Values.Concat( retiredVariants ).Count( t => !t.IsCompleted );

	/// <summary>Held at the start of each worker making a variant aside while set: for tests that need one still running.</summary>
	internal static System.Threading.ManualResetEventSlim MakingAsideGate { get; set; }

	// True with the variant (null: none, or not made yet; pendingVariant set then) when it's made aside; false to ask here
	bool MadeAside( (ShaderFile, string, string, FeatureKey, ulong) key, ShaderFile shader, ShaderAttributes attributes, string mode, FeatureKey features, out ShaderVariant variant )
	{
		variant = null;
		if ( !makingVariants.TryGetValue( key, out var making ) )
		{
			var inputs = attributes.VariantInputs();
			var library = shaders;
			pendingAside = true;
			pendingAsideKey = key;
			makingVariants[key] = Task.Run( () =>
			{
				MakingAsideGate?.Wait();
				List<string> asked = null;
				var made = library.Variant( shader, mode, features?.Values ?? [], inputs.GetCombo, name =>
				{
					(asked ??= new()).Add( name );
					return inputs.Get( name ) is float[] { Length: > 0 } f ? (int)f[0] : null;
				}, false, out var pending );
				return (made, pending, asked);
			} );
			pendingVariant = true;
			return true;
		}

		if ( !making.IsCompleted )
		{
			pendingVariant = true;
			pendingAside = true;
			pendingAsideKey = key;
			return true;
		}

		makingVariants.Remove( key );
		if ( !making.IsCompletedSuccessfully || making.Result.Pending )
		{
			// A failed worker build is retried on the recording thread so the caller receives the exception.
			waitedVariants.Add( key );
			return false;
		}

		// Made with the values asked for when it started, under a key that didn't read them all: made again here, for these
		if ( KeyIsStale( shader, attributes, key.Item5, making.Result.Asked ) ) return false;

		variant = making.Result.Variant;
		variants[key] = variant;
		return true;
	}

	/// <summary>
	/// Whether a draw redrawn every frame (the host recurring-draw scope) draws with its stand-in while its own variant is
	/// made or a builder makes its pipeline (on): the shader's generic form (<see cref="ShaderLibrary.GenericVariant"/>), which
	/// reads the dynamic combos it can at run time and drops what it discards by its coverage, bound by reflection, its
	/// pipeline linked at once from parts made ahead. A draw whose stand-in or its parts aren't made yet waits for its own.
	/// Off (<c>BOREALIS_STAND_INS=0</c>), to compare.
	/// </summary>
	public static bool StandIns { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_STAND_INS" ) != "0";

	// Stand-ins by the key of the variant they stand in for, made on a worker (null: none); and those made before the files
	// last changed, still running, which Dispose waits for
	readonly Dictionary<(ShaderFile, string, string, FeatureKey, ulong), Task<ShaderVariant>> standIns = new();
	readonly List<Task<ShaderVariant>> retiredStandIns = new();

	/// <summary>Stand-ins a worker is still making, for tests.</summary>
	internal int StandInsBeingMade => standIns.Values.Concat( retiredStandIns ).Count( t => !t.IsCompleted );

	/// <summary>Held at the start of each worker making a stand-in while set: for tests.</summary>
	internal static System.Threading.ManualResetEventSlim StandInGate { get; set; }

	/// <summary>Draws drawn with a stand-in (<see cref="StandIns"/>).</summary>
	public long StandInDraws { get; private set; }

	/// <summary>
	/// The stand-in for the variant a draw of <paramref name="shader"/> with these attributes asks for, or null while it's being
	/// made or when there's none. One made ahead (<see cref="ShaderLibrary.MakeStandIn"/>: the engine's own) is asked for here,
	/// its stages compiled; another is made on a worker, and its pipeline's shader parts queued.
	/// </summary>
	internal ShaderVariant StandIn( ShaderFile shader, ShaderAttributes attributes, string mode )
	{
		var features = MaterialOf( shader )?.Features ?? [];
		var featureKey = features.Length == 0 ? null : featureKeys.GetValue( features, static f => new FeatureKey( f ) );
		var key = (shader, mode, attributes.ComboKey( shader ), featureKey, SpecializationKey( shader, attributes ));
		if ( standIns.TryGetValue( key, out var making ) ) return making.IsCompletedSuccessfully ? making.Result : null;
		if ( standIns.Count >= MaxCachedVariants ) standIns.Clear();

		var library = shaders;
		var device = gpu;
		if ( library.IsMadeAhead( shader ) )
		{
			var found = library.GenericVariant( shader, mode, features, attributes.GetCombo, name => attributes.Get( name ) is float[] { Length: > 0 } f ? (int)f[0] : null, out var pending );
			if ( !pending )
			{
				QueueStandInParts( device, found );
				standIns[key] = Task.FromResult( found );
				return found;
			}
		}

		var inputs = attributes.VariantInputs();
		standIns[key] = Task.Run( () =>
		{
			StandInGate?.Wait();
			var made = library.GenericVariant( shader, mode, features, inputs.GetCombo, name => inputs.Get( name ) is float[] { Length: > 0 } f ? (int)f[0] : null, out _, wait: true );
			QueueStandInParts( device, made );
			return made;
		} );

		return null;
	}

	/// <summary>
	/// Queue a stand-in's pre-rasterisation and fragment parts on the builders (<see cref="Device.QueueFallbackParts"/>): they
	/// don't depend on the formats, so any draw's pipeline of it then links at once (<see cref="StandInPipeline"/>).
	/// </summary>
	internal static void QueueStandInParts( Device gpu, ShaderVariant standIn )
	{
		if ( standIn?.Vertex?.Bytecode is null || standIn.Mesh is not null ) return;
		var info = GraphicsInfo( standIn, Format.RGBA8Unorm, Format.Unknown, 1, null, PrimitiveTopology.TriangleList, null, false, 0 );
		if ( gpu.FastLinks( info ) ) gpu.QueueFallbackParts( info );
		else gpu.QueuePipelineParts( info, PipelineParts.PreRasterization | PipelineParts.FragmentShader, order: int.MinValue );
	}

	/// <summary>
	/// A stand-in's pipeline for a draw, by reflection (<see cref="Pipeline"/>'s, kept with them), made now when it links at
	/// once from its parts (<see cref="Device.LinksAtOnce"/>); invalid while they aren't made.
	/// </summary>
	PipelineHandle StandInPipeline( ShaderVariant standIn, Format color, Format depth, int samples, VertexStreamLayout layout, PrimitiveTopology topology, int stencil )
	{
		var ids = ReadsInstanceIds( standIn );
		var key = new PipelineKey( standIn, color, depth, samples, layout, topology, ids, 0, true, stencil );
		if ( pipelines.TryGetValue( key, out var made ) ) return made;

		var info = GraphicsInfo( standIn, color, depth, samples, layout, topology, null, ids, stencil, host?.ApplyOverlayStencil );
		if ( !gpu.LinksAtOnce( info ) ) return default;
		info.Name = $"{info.Name} stand-in";
		made = host is null ? gpu.CreateGraphicsPipeline( info ) : host.CreateGraphicsPipeline( info );
		pipelines[key] = made;
		return made;
	}

	/// <summary>
	/// For a draw whose variant is still being made (<see cref="VariantPending"/>), redrawn every frame: its stand-in when it
	/// can draw now (<see cref="StandIn"/>, <see cref="StandInPipeline"/>), else null and the draw waits for its variant.
	/// </summary>
	ShaderVariant PendingStandIn( ShaderFile shader, ShaderAttributes attributes, string mode, Format color, Format depth, int samples, VertexStreamLayout layout, PrimitiveTopology topology )
	{
		if ( !StandIns || !pendingVariant || !(host?.RedrawnEveryFrame ?? false) || color == Format.Unknown && depth == Format.Unknown ) return null;
		mode ??= shader.Modes[0].Name;
		if ( StandIn( shader, attributes, mode ) is not { Vertex.Bytecode: not null } standIn ) return null;
		var stencil = depth.HasStencil() ? OverlayStencil : 0;
		if ( (color == Format.Unknown ? 0 : host?.ReadyToolsPass( ToolsPass ) ?? 0) != 0 ) return null;
		if ( !StandInPipeline( standIn, color, depth, samples, layout, topology, stencil ).IsValid ) return null;
		StandInDraws++;
		return standIn;
	}

	/// <summary>
	/// Draw <paramref name="instances"/> instances of <paramref name="indexCount"/> indices with
	/// <paramref name="shader"/> inside the list's open rendering scope, into a colour target of
	/// <paramref name="color"/>. <paramref name="viewport"/> is what the shader reads as <c>Source( Viewport )</c>
	/// (x, y, width, height); it's also set as the viewport and scissor.
	/// </summary>
	public bool DrawIndexedInstanced( CommandList list, ShaderFile shader, ShaderAttributes attributes, Format color, int samples, BufferHandle indices, int indexCount, int instances, System.Numerics.Vector4 viewport, string mode = null )
		=> DrawIndexedInstanced( list, shader, attributes, color, Format.Unknown, samples, indices, indexCount, instances, viewport, mode );

	/// <summary>
	/// As the overload without <paramref name="depth"/>, in a scope with a depth target of that format
	/// (<see cref="Format.Unknown"/> for none), which the shader's depth state tests and writes.
	/// </summary>
	public bool DrawIndexedInstanced( CommandList list, ShaderFile shader, ShaderAttributes attributes, Format color, Format depth, int samples, BufferHandle indices, int indexCount, int instances, System.Numerics.Vector4 viewport, string mode = null )
	{
		var variant = VariantOrAside( shader, attributes, mode, aside: true );
		var standIn = variant is null && (variant = PendingStandIn( shader, attributes, mode, color, depth, samples, null, PrimitiveTopology.TriangleList )) is not null;
		if ( variant?.Vertex?.Bytecode is null ) return false;

		var ids = BindForDraw( list, variant, attributes, color, depth, samples, null, PrimitiveTopology.TriangleList, viewport, shader, mode, standIn );
		list.SetVertexBuffer( 0, defaults.VertexDefaults );
		if ( ids ) list.SetVertexBuffer( 1, InstanceIds.Buffer, InstanceIds.Offset );
		list.SetIndexBuffer( indices, IndexFormat.UInt32 );
		list.DrawIndexed( indexCount, instances );
		return true;
	}

	/// <summary>
	/// Whether a draw of <paramref name="shader"/> with these attributes in <paramref name="mode"/> reads its instance's index
	/// (<c>SV_InstanceID</c>), so leaving instances out would change what it draws; true when it can't tell.
	/// </summary>
	public bool ReadsInstanceIndex( ShaderFile shader, ShaderAttributes attributes, string mode = null )
		=> Variant( shader, attributes, mode )?.Vertex?.Reflection is not { } reflection || reflection.ReadsInstanceIndex;

	/// <summary>
	/// Draw <paramref name="vertexCount"/> vertices of <paramref name="layout"/> from <paramref name="vertices"/> at
	/// <paramref name="offset"/>, as <paramref name="topology"/>, inside the list's open rendering scope. The rest is as
	/// <see cref="DrawIndexedInstanced(CommandList, ShaderFile, ShaderAttributes, Format, int, BufferHandle, int, int, System.Numerics.Vector4, string)"/>.
	/// </summary>
	public bool Draw( CommandList list, ShaderFile shader, ShaderAttributes attributes, Format color, int samples, BufferHandle vertices, long offset, VertexStreamLayout layout, int vertexCount, PrimitiveTopology topology, System.Numerics.Vector4 viewport, string mode = null )
		=> Draw( list, shader, attributes, color, Format.Unknown, samples, vertices, offset, layout, vertexCount, topology, viewport, mode );

	/// <summary>
	/// As the overload without <paramref name="depth"/>, in a scope with a depth target of that format
	/// (<see cref="Format.Unknown"/> for none), which the shader's depth state tests and writes.
	/// </summary>
	public bool Draw( CommandList list, ShaderFile shader, ShaderAttributes attributes, Format color, Format depth, int samples, BufferHandle vertices, long offset, VertexStreamLayout layout, int vertexCount, PrimitiveTopology topology, System.Numerics.Vector4 viewport, string mode = null )
	{
		var variant = VariantOrAside( shader, attributes, mode, aside: true );
		var standIn = variant is null && (variant = PendingStandIn( shader, attributes, mode, color, depth, samples, layout, topology )) is not null;
		if ( variant?.Vertex?.Bytecode is null ) return false;

		// A vertex stage that expands primitives (where the .shader had a geometry stage) runs its vertices once per
		// primitive, an instance each, reading the primitive's vertices as per-instance streams 0, 2 and 3
		var expansion = variant.Expansion;
		var instances = 1;
		if ( expansion.Expands )
		{
			instances = expansion.Primitives( topology, vertexCount );
			if ( instances < 0 || layout is null ) return false;
			if ( instances == 0 ) return true;
		}

		var ids = BindForDraw( list, variant, attributes, color, depth, samples, layout, topology, viewport, shader, mode, standIn );
		list.SetVertexBuffer( 0, vertices, offset );
		list.SetVertexBuffer( 1, defaults.VertexDefaults );
		if ( !expansion.Expands )
		{
			if ( ids ) list.SetVertexBuffer( 2, InstanceIds.Buffer, InstanceIds.Offset );
			list.Draw( vertexCount );
			return true;
		}

		// A strip's later corners read streams of their own a vertex on; a list's read stream 0 (Pipeline)
		for ( int corner = expansion.Step( topology ); corner < expansion.Corners; corner++ ) list.SetVertexBuffer( 1 + corner, vertices, offset + corner * layout.Stride );
		if ( ids ) list.SetVertexBuffer( 1 + expansion.Corners, InstanceIds.Buffer, InstanceIds.Offset );
		list.Draw( expansion.Vertices, instances );
		return true;
	}

	/// <summary>
	/// Draw <paramref name="instances"/> instances of <paramref name="indexCount"/> 32-bit indices from
	/// <paramref name="firstIndex"/> in <paramref name="indices"/>, reading vertices of <paramref name="layout"/> from
	/// <paramref name="vertices"/> offset by <paramref name="baseVertex"/>, as triangles: a model's draw call, as
	/// <c>Graphics.DrawModelInstanced</c> draws it. False for a variant that expands primitives. The rest is as
	/// <see cref="Draw(CommandList, ShaderFile, ShaderAttributes, Format, Format, int, BufferHandle, long, VertexStreamLayout, int, PrimitiveTopology, System.Numerics.Vector4, string)"/>.
	/// </summary>
	public bool DrawIndexed( CommandList list, ShaderFile shader, ShaderAttributes attributes, Format color, Format depth, int samples, BufferHandle vertices, VertexStreamLayout layout, BufferHandle indices, int firstIndex, int indexCount, int baseVertex, int instances, System.Numerics.Vector4 viewport, string mode = null )
	{
		var variant = VariantOrAside( shader, attributes, mode, aside: true );
		var standIn = variant is null && (variant = PendingStandIn( shader, attributes, mode, color, depth, samples, layout, PrimitiveTopology.TriangleList )) is not null;
		if ( variant?.Vertex?.Bytecode is null || variant.Expansion.Expands ) return false;

		var ids = BindForDraw( list, variant, attributes, color, depth, samples, layout, PrimitiveTopology.TriangleList, viewport, shader, mode, standIn );
		list.SetVertexBuffer( 0, vertices );
		list.SetVertexBuffer( 1, defaults.VertexDefaults );
		if ( ids ) list.SetVertexBuffer( 2, InstanceIds.Buffer, InstanceIds.Offset );
		list.SetIndexBuffer( indices, IndexFormat.UInt32 );
		list.DrawIndexed( indexCount, instances, firstIndex, baseVertex );
		return true;
	}

	/// <summary>
	/// Draw <paramref name="draw"/>'s geometry inside the list's open rendering scope. A variant that expands primitives
	/// draws only vertices from a buffer, unindexed, one instance, with the counts here: false for the rest. The rest is as
	/// <see cref="Draw(CommandList, ShaderFile, ShaderAttributes, Format, Format, int, BufferHandle, long, VertexStreamLayout, int, PrimitiveTopology, System.Numerics.Vector4, string)"/>.
	/// </summary>
	public bool Draw( CommandList list, ShaderFile shader, ShaderAttributes attributes, Format color, Format depth, int samples, in GeometryDraw draw, System.Numerics.Vector4 viewport, string mode = null )
	{
		var layout = draw.Vertices.IsValid ? draw.Layout : null;
		var variant = VariantOrAside( shader, attributes, mode, aside: true );
		var standIn = variant is null && (variant = PendingStandIn( shader, attributes, mode, color, depth, samples, layout, draw.Topology )) is not null;
		if ( variant?.Vertex?.Bytecode is null ) return false;

		var indirect = draw.Arguments.IsValid;
		var indexed = draw.Indices.IsValid;
		if ( variant.Expansion.Expands )
		{
			if ( layout is null || indexed || indirect || draw.Instances > 1 ) return false;
			return Draw( list, shader, attributes, color, depth, samples, draw.Vertices, draw.VertexOffset + (long)draw.First * layout.Stride, layout, draw.Count, draw.Topology, viewport, mode );
		}

		var ids = BindForDraw( list, variant, attributes, color, depth, samples, layout, draw.Topology, viewport, shader, mode, standIn );
		if ( layout is null )
		{
			list.SetVertexBuffer( 0, defaults.VertexDefaults );
			if ( ids ) list.SetVertexBuffer( 1, InstanceIds.Buffer, InstanceIds.Offset );
		}
		else
		{
			list.SetVertexBuffer( 0, draw.Vertices, draw.VertexOffset );
			list.SetVertexBuffer( 1, defaults.VertexDefaults );
			if ( ids ) list.SetVertexBuffer( 2, InstanceIds.Buffer, InstanceIds.Offset );
		}

		if ( indexed ) list.SetIndexBuffer( draw.Indices, draw.IndexFormat, draw.IndexOffset );

		var instances = Math.Max( draw.Instances, 1 );
		DrawGeometry( list, draw, indexed, indirect, instances );
		return true;
	}

	internal static void DrawGeometry( CommandList list, in GeometryDraw draw, bool indexed, bool indirect, int instances )
	{
		if ( indirect && indexed ) list.DrawIndexedIndirect( draw.Arguments, draw.ArgumentsOffset, draw.DrawCount, draw.Stride > 0 ? draw.Stride : 20 );
		else if ( indirect ) list.DrawIndirect( draw.Arguments, draw.ArgumentsOffset, draw.DrawCount, draw.Stride > 0 ? draw.Stride : 16 );
		else if ( indexed ) list.DrawIndexed( draw.Count, instances, draw.First, draw.BaseVertex );
		else list.Draw( draw.Count, instances, draw.First );
	}

	struct ObjectMemo
	{
		public ShaderVariant Variant;
		public VertexStreamLayout Layout;
		public bool Ids, Redrawn;
		public Format Color, Depth;
		public int Samples;
		public PrimitiveTopology Topology;
		public int Tools;
		public int Stencil;
		public MaterialObject Found;
	}

	const int ObjectMemos = 128;
	readonly ObjectMemo[] objectMemo = new ObjectMemo[ObjectMemos];

	static int ObjectSlot( ShaderVariant variant, VertexStreamLayout layout, Format color, Format depth, int samples ) =>
		(RuntimeHelpers.GetHashCode( variant ) + RuntimeHelpers.GetHashCode( layout ) * 31 + (int)color * 7 + (int)depth * 13 + samples) & (ObjectMemos - 1);

	MaterialObject RememberedObject( ShaderVariant variant, VertexStreamLayout layout, bool ids, Format color, Format depth, int samples, PrimitiveTopology topology, int tools, bool redrawn, int stencil )
	{
		ref readonly var memo = ref objectMemo[ObjectSlot( variant, layout, color, depth, samples )];
		if ( ReferenceEquals( memo.Variant, variant ) && ReferenceEquals( memo.Layout, layout ) && memo.Ids == ids && memo.Color == color && memo.Depth == depth && memo.Samples == samples && memo.Topology == topology && memo.Tools == tools && memo.Redrawn == redrawn && memo.Stencil == stencil ) return memo.Found;
		return null;
	}

	// Bind a draw's pipeline and resources; true when it reads the lent instance ids, which the caller binds after its streams
	// With shader (a .shader's draw, by its mode), a draw redrawn every frame whose pipeline a builder is still making draws
	// with its stand-in instead (StandIns), as one already standing in for its variant does (standIn)
	bool BindForDraw( CommandList list, ShaderVariant variant, ShaderAttributes attributes, Format color, Format depth, int samples, VertexStreamLayout layout, PrimitiveTopology topology, System.Numerics.Vector4 viewport, ShaderFile shader = null, string mode = null, bool standIn = false )
	{
		if ( host?.DrawMarker( variant ) is { } marker ) list.Marker( marker );
		if ( CheckBindings ) Checks.Check( variant, attributes );
		var ids = ReadsInstanceIds( variant );
		var redrawn = host?.RedrawnEveryFrame ?? false;
		var tools = color == Format.Unknown ? 0 : host?.ReadyToolsPass( ToolsPass ) ?? 0;
		var stencil = depth.HasStencil() ? OverlayStencil : 0;
		if ( standIn )
		{
			// Linked already (PendingStandIn), by reflection: material objects don't write the combos it reads
			list.SetPipeline( StandInPipeline( variant, color, depth, samples, layout, topology, stencil ) );
			SetViewport( list, viewport );
			Bind( list, variant, attributes, viewport );
			return Finish( variant );
		}

		var materialObject = MaterialObjects ? RememberedObject( variant, layout, ids, color, depth, samples, topology, tools, redrawn, stencil ) : null;
		var objects = materialObject is not null ? HasPassSpace( materialObject.Layout ) : Objects( variant );
		if ( objects && materialObject is null )
		{
			var key = new MaterialObjectCache.Key( null, variant, LayoutKey( layout, ids ), color, depth, samples, false, false, topology, Tools: tools, Redrawn: redrawn, Stencil: stencil );
			materialObject = cache.Get( key, immediate: true, (Drawer: this, Variant: variant, Color: color, Depth: depth, Samples: samples, Layout: layout, Topology: topology, Tools: tools, Ids: ids, Redrawn: redrawn, Stencil: stencil),
				static ( s, materialLayout ) => s.Drawer.Pipeline( s.Variant, s.Color, s.Depth, s.Samples, s.Layout, s.Topology, materialLayout.Sets, s.Tools, s.Ids, s.Redrawn, s.Stencil ), ownsPipeline: true );
			objectMemo[ObjectSlot( variant, layout, color, depth, samples )] = new ObjectMemo { Variant = variant, Layout = layout, Ids = ids, Redrawn = redrawn, Color = color, Depth = depth, Samples = samples, Topology = topology, Tools = tools, Stencil = stencil, Found = materialObject };
		}

		var pipeline = objects ? materialObject.Pipeline : Pipeline( variant, color, depth, samples, layout, topology, null, tools, ids, redrawn, stencil );
		if ( redrawn && !gpu.IsReady( pipeline ) )
		{
			// Its stand-in while a builder makes it, when that links at once; else it waits for its own as it's bound
			mode ??= shader?.Modes[0].Name;
			if ( StandIns && shader is not null && tools == 0 && StandIn( shader, attributes, mode ) is { Vertex.Bytecode: not null } stand && !ReferenceEquals( stand, variant )
				&& stand.Expansion.Equals( variant.Expansion ) && StandInPipeline( stand, color, depth, samples, layout, topology, stencil ) is { IsValid: true } standInPipeline )
			{
				StandInDraws++;
				list.SetPipeline( standInPipeline );
				SetViewport( list, viewport );
				Bind( list, stand, attributes, viewport );
				return Finish( stand );
			}
		}

		if ( objects )
		{
			if ( materialObject is null )
			{
				var key = new MaterialObjectCache.Key( null, variant, LayoutKey( layout, ids ), color, depth, samples, false, false, topology, Tools: tools, Redrawn: redrawn, Stencil: stencil );
				materialObject = cache.Get( key, immediate: true, (Drawer: this, Variant: variant, Color: color, Depth: depth, Samples: samples, Layout: layout, Topology: topology, Tools: tools, Ids: ids, Redrawn: redrawn, Stencil: stencil),
					static ( s, materialLayout ) => s.Drawer.Pipeline( s.Variant, s.Color, s.Depth, s.Samples, s.Layout, s.Topology, materialLayout.Sets, s.Tools, s.Ids, s.Redrawn, s.Stencil ), ownsPipeline: true );
				objectMemo[ObjectSlot( variant, layout, color, depth, samples )] = new ObjectMemo { Variant = variant, Layout = layout, Ids = ids, Redrawn = redrawn, Color = color, Depth = depth, Samples = samples, Topology = topology, Tools = tools, Stencil = stencil, Found = materialObject };
			}

			SetViewport( list, viewport );
			BindObject( list, materialObject, attributes, viewport );
		}
		else
		{
			list.SetPipeline( pipeline );
			SetViewport( list, viewport );
			Bind( list, variant, attributes, viewport );
		}

		return Finish( variant );

		// The stencil reference and depth bias of what's drawn; whether it reads the lent instance ids
		bool Finish( ShaderVariant drawn )
		{
			if ( host is not null ) host.SetStencilReference( list, depth, stencil, drawn.State );
			else if ( depth.HasStencil() && drawn.State is { StencilTest: true } state ) list.SetStencilReference( (byte)state.StencilReference );

			// The depth bias drawing into depth alone (a shadow map's) is dynamic; with colour, the shader's own
			if ( color == Format.Unknown && depth != Format.Unknown ) list.SetDepthBias( DepthBias.Constant, DepthBias.Slope );
			else if ( drawn.State.HasDepthBias ) list.SetDepthBias( drawn.State.DepthBiasConstant, drawn.State.DepthBiasSlope, drawn.State.DepthBiasClamp );
			return ReadsInstanceIds( drawn );
		}
	}

	/// <summary>Whether this draw binds through material objects: they're on, and the frame's pass constants have room for it.</summary>
	bool Objects( ShaderVariant variant ) => MaterialObjects && HasPassSpace( Cache.LayoutOf( variant, immediate: true ) );

	bool HasPassSpace( MaterialLayout layout )
	{
		if ( Cache.PassSpace >= layout.ImmediateBytes ) return true;
		Fallbacks++;
		return false;
	}

	void BindObject( CommandList list, MaterialObject materialObject, ShaderAttributes attributes, System.Numerics.Vector4 viewport )
	{
		if ( bindings.Slot < 0 ) bindings.Slot = cache.NewSlot();
		bindings.Viewport = viewport;
		var bound = default( PipelineHandle );
		var values = AttributeStateOf( list, attributes, viewport );

		// Read from the state's copy of the values, equal to the draw's: flat, where the draw's may show a set through under it
		bindings.Attributes = values.Values;
		bindings.AttributesEpoch = values.Id;
		bindings.Structure = values.Structure >= 0 ? values.Structure : values.Structure = StructureOf( attributes );
		var material = Material;
		materialObject.BindImmediate( list, ref bound, material, material?.Version ?? 0, bindings );
		bindings.Attributes = null;
	}

	// Cache values per list, frame and viewport. Id identifies constant values. Structure identifies descriptor
	// handles.
	sealed class AttributeState
	{
		public ShaderAttributes Source;
		public int Version;
		public long Id;
		public long Structure = -1;
		public readonly ShaderAttributes Values = new();

		public void Forget()
		{
			Source = null;
			Structure = -1;
			Values.Clear();
		}
	}

	// Keep enough states for the material groups a pass cycles through.
	const int AttributeStatesKept = 8, StructuresKept = 1024;
	readonly AttributeState[] attributeStates = new AttributeState[AttributeStatesKept];
	int attributeStateNext;

	// Handle sets by content (SameStructure), each with a stable id; hashed since attribute sets churn every frame.
	sealed class StructureKey
	{
		public long Id;
		public StructureKey Next;
		public readonly ShaderAttributes.Structure Snapshot = new();
	}

	readonly Dictionary<int, StructureKey> structures = new();

	// Reuse evicted keys and their entry arrays when attribute handles change.
	readonly Stack<StructureKey> spareStructures = new();
	(ShaderAttributes Source, int Revision, long Id) lastStructure;

	long StructureOf( ShaderAttributes attributes )
	{
		// Structure ids are never reused, so an id remains valid for its original handles after eviction.
		if ( attributes.HasStructureFrom( drawerId ) ) return attributes.StructureId;

		long id;
		var stable = attributes.TryGetStructureRevision( out var revision );
		if ( stable && ReferenceEquals( attributes, lastStructure.Source ) && revision == lastStructure.Revision ) id = lastStructure.Id;
		else
		{
			id = FindStructure( attributes );
			if ( stable ) lastStructure = (attributes, revision, id);
		}

		attributes.KeepStructure( drawerId, id );
		return id;
	}

	// Drawers by number, so a set names the drawer that gave its structure id without holding it
	static int drawerIds;
	readonly int drawerId = System.Threading.Interlocked.Increment( ref drawerIds );

	long FindStructure( ShaderAttributes attributes )
	{
		var hash = attributes.StructureHash();
		structures.TryGetValue( hash, out var first );
		for ( var known = first; known is not null; known = known.Next )
		{
			if ( attributes.SameStructure( known.Snapshot ) ) return known.Id;
		}

		if ( structures.Count >= StructuresKept )
		{
			foreach ( var kept in structures.Values )
			{
				for ( var key = kept; key is not null; key = key.Next ) spareStructures.Push( key );
			}

			structures.Clear();
			first = null;
		}

		if ( !spareStructures.TryPop( out var made ) ) made = new StructureKey();
		made.Next = first;
		made.Id = cache.NextEpoch();
		attributes.CopyStructureTo( made.Snapshot );
		structures[hash] = made;
		return made.Id;
	}

	CommandList passList;
	long passFrame;
	System.Numerics.Vector4 passViewport;

	AttributeState AttributeStateOf( CommandList list, ShaderAttributes attributes, System.Numerics.Vector4 viewport )
	{
		var frame = cache.Frame;
		if ( !ReferenceEquals( list, passList ) || frame != passFrame || viewport != passViewport )
		{
			(passList, passFrame, passViewport) = (list, frame, viewport);
			foreach ( var state in attributeStates ) state?.Forget();
		}

		var version = attributes.ValuesVersion;
		if ( attributes.Stable )
		{
			foreach ( var state in attributeStates )
			{
				if ( state is not null && ReferenceEquals( state.Source, attributes ) && state.Version == version ) return state;
			}
		}

		foreach ( var state in attributeStates )
		{
			if ( state?.Source is null || !attributes.SameValues( state.Values ) ) continue;
			state.Source = attributes;
			state.Version = version;
			return state;
		}

		var made = attributeStates[attributeStateNext] ??= new AttributeState();
		attributeStateNext = (attributeStateNext + 1) % AttributeStatesKept;
		made.Forget();
		made.Source = attributes;
		made.Version = version;
		made.Values.CopyValuesFrom( attributes );
		made.Id = cache.NextEpoch();
		return made;
	}

	/// <summary>Forget the last draws' lists, materials and attributes so their owners can be collected.</summary>
	internal void ReleasePass()
	{
		passList = null;
		GeometryDrawer?.ReleasePass();
		foreach ( var state in attributeStates ) state?.Forget();
		structures.Clear();
		lastStructure = default;
		Array.Clear( variantMemo );
		Array.Clear( objectMemo );
	}

	/// <summary>
	/// Run a compute shader over <paramref name="x"/> by <paramref name="y"/> by <paramref name="z"/> threads (divided
	/// by its thread group size, as native does), outside any rendering scope. Storage textures bind by attribute too.
	/// </summary>
	public bool Dispatch( CommandList list, ShaderFile shader, ShaderAttributes attributes, int x, int y, int z, string mode = null )
	{
		return Dispatch( list, Variant( shader, attributes, mode ), attributes, x, y, z );
	}

	/// <summary>
	/// <see cref="Dispatch(CommandList, ShaderFile, ShaderAttributes, int, int, int, string)"/> with the variant already found
	/// (<see cref="Variant"/>), for a caller that needed it first.
	/// </summary>
	internal bool Dispatch( CommandList list, ShaderVariant variant, ShaderAttributes attributes, int x, int y, int z )
	{
		if ( variant?.Compute?.Bytecode is null || !BindForDispatch( list, variant, attributes ) ) return false;
		var (gx, gy, gz) = variant.Compute.Bytecode.ThreadGroupSize;
		gx = Math.Max( gx, 1 );
		gy = Math.Max( gy, 1 );
		gz = Math.Max( gz, 1 );
		list.Dispatch( (x + gx - 1) / gx, (y + gy - 1) / gy, (z + gz - 1) / gz );
		return true;
	}

	/// <summary>
	/// Run a compute shader over the thread groups (not threads) that <paramref name="arguments"/> holds at
	/// <paramref name="offset"/> bytes - three 32-bit counts, written by an earlier pass - as native's indirect dispatch does.
	/// The rest is as <see cref="Dispatch(CommandList, ShaderFile, ShaderAttributes, int, int, int, string)"/>.
	/// </summary>
	public bool DispatchIndirect( CommandList list, ShaderFile shader, ShaderAttributes attributes, BufferHandle arguments, long offset, string mode = null )
	{
		return DispatchIndirect( list, Variant( shader, attributes, mode ), attributes, arguments, offset );
	}

	/// <summary>
	/// <see cref="DispatchIndirect(CommandList, ShaderFile, ShaderAttributes, BufferHandle, long, string)"/> with the variant
	/// already found (<see cref="Variant"/>).
	/// </summary>
	internal bool DispatchIndirect( CommandList list, ShaderVariant variant, ShaderAttributes attributes, BufferHandle arguments, long offset )
	{
		if ( variant?.Compute?.Bytecode is null || !BindForDispatch( list, variant, attributes ) ) return false;
		list.DispatchIndirect( arguments, offset );
		return true;
	}

	// Bind a dispatch's pipeline and resources; a pipeline a builder is making is waited for
	bool BindForDispatch( CommandList list, ShaderVariant variant, ShaderAttributes attributes )
	{
		if ( CheckBindings ) Checks.Check( variant, attributes );
		if ( MaterialObjects )
		{
			// Found in the cache once a variant: an object with no material is never made again
			if ( !computeObjects.TryGetValue( variant, out var materialObject ) )
			{
				var key = new MaterialObjectCache.Key( null, variant, null, Format.Unknown, Format.Unknown, 0, false, false );
				computeObjects[variant] = materialObject = Cache.Get( key, immediate: true, (Drawer: this, Variant: variant), static ( s, layout ) => s.Drawer.ComputePipeline( s.Variant, layout.Sets ), ownsPipeline: true );
			}

			if ( cache.PassSpace >= materialObject.Layout.ImmediateBytes )
			{
				BindObject( list, materialObject, attributes, default );
				return true;
			}

			Fallbacks++;
		}

		list.SetPipeline( ComputePipeline( variant, null ) );
		Bind( list, variant, attributes, default );
		return true;
	}

	readonly Dictionary<ShaderVariant, MaterialObject> computeObjects = new();

	/// <summary>
	/// The compute pipeline a dispatch of <paramref name="variant"/> binds by reflection with (made once), for a caller that
	/// fills the variant's transient sets itself.
	/// </summary>
	internal PipelineHandle ReflectedComputePipeline( ShaderVariant variant ) => ComputePipeline( variant, null );

	/// <summary>A compute pipeline for the reflection path (cached here) or for a material object's sets (the object keeps it).</summary>
	PipelineHandle ComputePipeline( ShaderVariant variant, BindingLayoutHandle[] sets )
	{
		if ( sets is null && computePipelines.TryGetValue( variant, out var cached ) ) return cached;

		var pipeline = gpu.CreateComputePipeline( ComputeInfo( variant, sets ) );
		if ( sets is null ) computePipelines[variant] = pipeline;
		return pipeline;
	}

	/// <summary>
	/// What a compute pipeline of <paramref name="variant"/> is made from, with a material object's
	/// <paramref name="sets"/> or (null) the variant's own, as a dispatch by reflection binds them. What
	/// <see cref="Device.QueueComputePipeline"/> is given to make one ahead.
	/// </summary>
	internal static ComputePipelineInfo ComputeInfo( ShaderVariant variant, BindingLayoutHandle[] sets = null ) => new()
	{
		Shader = variant.Compute.Module,
		Entry = variant.Compute.Bytecode.EntryPoint( ShaderProgramType.Compute ),
		Constants = variant.Compute.Constants,
		Sets = sets ?? variant.Sets,
		Name = variant.ToString(),
	};

	/// <summary>
	/// The depth range draws map to, 0 to 1 by default: a frame's own where drawing lands inside it (a custom object in one of
	/// Borealis's layers, whose view may keep part of the range for its 3D skybox).
	/// </summary>
	public (float Min, float Max) DepthRange { get; set; } = (0, 1);

	/// <summary>
	/// The rasterizer depth bias of draws into depth alone, none by default: a shadow map's, as native's shadow layers override
	/// their draws' (<c>RsDepthBiasStateOverride_t</c>). Draws with colour take their shader's own.
	/// </summary>
	public (int Constant, float Slope) DepthBias { get; set; }

	/// <summary>
	/// Where draws are kept inside besides their viewport (x, y, width, height), or null.
	/// </summary>
	internal System.Numerics.Vector4? Clip { get; set; }

	internal void SetViewport( CommandList list, System.Numerics.Vector4 viewport )
	{
		list.SetViewport( viewport.X, viewport.Y, viewport.Z, viewport.W, DepthRange.Min, DepthRange.Max );
		if ( Clip is { } clip )
		{
			var left = Math.Max( (int)viewport.X, (int)clip.X );
			var top = Math.Max( (int)viewport.Y, (int)clip.Y );
			var right = Math.Min( (int)viewport.X + (int)MathF.Ceiling( viewport.Z ), (int)MathF.Ceiling( clip.X + clip.Z ) );
			var bottom = Math.Min( (int)viewport.Y + (int)MathF.Ceiling( viewport.W ), (int)MathF.Ceiling( clip.Y + clip.W ) );
			list.SetScissor( left, top, Math.Max( right - left, 0 ), Math.Max( bottom - top, 0 ) );
			return;
		}

		list.SetScissor( (int)viewport.X, (int)viewport.Y, (int)MathF.Ceiling( viewport.Z ), (int)MathF.Ceiling( viewport.W ) );
	}

	/// <summary>
	/// A graphics pipeline for the reflection path (cached here) or for a material object's sets (the object keeps it). For
	/// draws <paramref name="redrawn"/> every frame (the host recurring-draw scope) one not made yet is made on the device's
	/// workers (a draw with no stand-in skips unless <see cref="CommandList.WaitForPipelines"/> is set); those are kept apart
	/// from the ones other draws wait for.
	/// </summary>
	PipelineHandle Pipeline( ShaderVariant variant, Format color, Format depth, int samples, VertexStreamLayout layout, PrimitiveTopology topology, BindingLayoutHandle[] sets, int tools, bool ids, bool redrawn, int stencil )
	{
		var key = new PipelineKey( variant, color, depth, samples, layout, topology, ids, tools, redrawn, stencil );
		if ( sets is null && pipelines.TryGetValue( key, out var pipeline ) ) return pipeline;

		var info = GraphicsInfo( variant, color, depth, samples, layout, topology, sets, ids, stencil, host?.ApplyOverlayStencil );
		if ( tools != 0 ) host?.ApplyToolsPass( ref info, variant, tools );
		info.MadeOnBuilders = redrawn;
		pipeline = host is null ? gpu.CreateGraphicsPipeline( info ) : host.CreateGraphicsPipeline( info );
		if ( sets is null ) pipelines[key] = pipeline;
		return pipeline;
	}

	/// <summary>
	/// What a draw's graphics pipeline is made from (<see cref="Pipeline"/>) outside a tools view: also what a load gives
	/// <see cref="Device.QueuePipelineParts"/> to make its parts ahead (the host startup queue).
	/// </summary>
	internal static GraphicsPipelineInfo GraphicsInfo( ShaderVariant variant, Format color, Format depth, int samples, VertexStreamLayout layout, PrimitiveTopology topology, BindingLayoutHandle[] sets, bool ids, int stencil, ApplyStencil applyStencil = null )
	{
		// Inputs the stream lacks (or every input, with no stream) read the default stream. No colour format draws into
		// depth alone. With instance ids, TEXCOORD13 reads them from a stream after the default one, per instance
		GraphicsPipelineInfo info;
		Format[] colors = color == Format.Unknown ? [] : [color];

		// Into depth alone, the depth bias is dynamic (DepthBias)
		var depthBias = color == Format.Unknown && depth != Format.Unknown;
		var idsStream = new VertexBufferLayout( sizeof( uint ), VertexStepRate.Instance );
		if ( layout is null )
		{
			var attributes = ShaderDefaults.MapVertices( variant.VertexInputs, input => ids && IsInstanceId( input ) ? new VertexAttribute( 0, 1, VertexFormat.UInt, 0 ) : null, defaultBuffer: 0 );
			info = variant.PipelineInfo( ids ? [new VertexBufferLayout( 0 ), idsStream] : [new VertexBufferLayout( 0 )], attributes, colors, depth, samples, depthBias, null );
		}
		else if ( variant.Expansion is { Expands: true } expansion )
		{
			// Each instance expands one primitive. Corners within a list's stride share stream 0 so the last primitive stays
			// in bounds. Strip corners beyond the stride use streams 2 and 3, and the instance-id stream never advances.
			var vertices = expansion.Step( topology );
			var step = new VertexBufferLayout( layout.Stride * vertices, VertexStepRate.Instance );
			var idStream = 1 + expansion.Corners;
			var attributes = ShaderDefaults.MapVertices( variant.VertexInputs, input =>
			{
				if ( ids && IsInstanceId( input ) ) return new VertexAttribute( 0, idStream, VertexFormat.UInt, 0 );
				var corner = expansion.Corner( input );
				if ( layout.Find( input.Semantic, expansion.SemanticIndex( input ) ) is not { } field || !SameKind( field, input ) ) return null;
				return corner < vertices ? new VertexAttribute( 0, 0, field.Format, field.Offset + corner * layout.Stride ) : new VertexAttribute( 0, 1 + corner, field.Format, field.Offset );
			}, defaultBuffer: 1 );
			VertexBufferLayout[] streams = expansion.Corners switch { 3 => [step, new( 0 ), step, step], 2 => [step, new( 0 ), step], _ => [step, new( 0 )] };
			if ( ids ) streams = [.. streams, new VertexBufferLayout( 0, VertexStepRate.Instance )];
			info = variant.PipelineInfo( streams, attributes, colors, depth, samples, depthBias, null );
			topology = expansion.Topology;
		}
		else
		{
			var attributes = ShaderDefaults.MapVertices( variant.VertexInputs, input =>
				ids && IsInstanceId( input ) ? new VertexAttribute( 0, 2, VertexFormat.UInt, 0 )
				: layout.Find( input ) is { } field && SameKind( field, input ) ? new VertexAttribute( 0, 0, Signed( field.Format, input ), field.Offset ) : null, defaultBuffer: 1 );
			info = variant.PipelineInfo( ids ? [new VertexBufferLayout( layout.Stride ), new VertexBufferLayout( 0 ), idsStream] : [new VertexBufferLayout( layout.Stride ), new VertexBufferLayout( 0 )], attributes, colors, depth, samples, depthBias, null );
		}

		info.Topology = topology;
		if ( sets is not null ) info.Sets = sets;
		applyStencil?.Invoke( ref info, stencil );
		return info;
	}

	// A field the shader reads as the other kind (integers as floats, or the other way round) reads the default stream, as a
	// model's draws do (BackendDevice.Pipeline)
	static bool SameKind( in VertexField field, in VertexInput input )
		=> field.Format.IsInteger() == (input.Kind != SpirvScalar.Float);

	// A 32-bit integer field takes the signedness the shader reads it with: the bits are the same
	static VertexFormat Signed( VertexFormat format, in VertexInput input ) => format switch
	{
		VertexFormat.UInt when input.Kind == SpirvScalar.Int => VertexFormat.Int,
		VertexFormat.Int when input.Kind == SpirvScalar.UInt => VertexFormat.UInt,
		_ => format,
	};

	/// <summary>
	/// The binding a reflected resource gets from a draw's attribute value, or for a material variable the material's
	/// texture (<see cref="Material"/>) or its placeholder, kept per pass slot of the layout.
	/// </summary>
	Binding Resource( in ShaderResource resource, object value, MaterialLayout layout = null, int set = 0, int slot = 0 )
	{
		switch ( resource.Kind )
		{
			case ShaderResourceKind.Texture:
				if ( resource.Variable?.Source == VariableSource.Material && Material is { } material ) return MaterialTexture( material, resource, layout, set, slot );
				if ( value is TextureHandle texture ) return Binding.Sampled( resource.Binding, texture, resource.Variable.RenderStateId == 1 && gpu.InfoOf( texture ).Format.HasSrgb() );
				if ( value is TextureViewHandle view ) return Binding.Sampled( resource.Binding, view );
				break;

			case ShaderResourceKind.Buffer when value is BufferHandle buffer:
				return Binding.Storage( resource.Binding, buffer );

			case ShaderResourceKind.StorageTexture:
				if ( value is TextureHandle storage ) return Binding.StorageTexture( resource.Binding, storage );
				if ( value is TextureViewHandle storageView ) return Binding.StorageTexture( resource.Binding, storageView );
				break;

			case ShaderResourceKind.Counter when value is BufferHandle counter:
				return Binding.Storage( resource.Binding, counter );
		}

		return layout is null ? defaults.For( resource ) : layout.Placeholder( set, slot );
	}

	/// <summary>
	/// The attribute value a resource binds: the one set under its name, or for a buffer's hidden counter, under the counter's
	/// name (<see cref="ShaderResource.CounterName"/>).
	/// </summary>
	object Value( in ShaderResource resource, ShaderAttributes attributes )
	{
		if ( resource.Variable is not { } variable ) return null;
		if ( resource.Kind != ShaderResourceKind.Counter ) return attributes.Get( variable.BindingId );
		var name = resource.Name;
		if ( !counterNames.TryGetValue( name, out var counter ) ) counterNames[name] = counter = ShaderResource.CounterName( name );
		return attributes.Get( counter );
	}

	readonly Dictionary<string, string> counterNames = new();

	void Bind( CommandList list, ShaderVariant variant, ShaderAttributes attributes, System.Numerics.Vector4 viewport )
	{
		Span<Binding> bindings = stackalloc Binding[64];
		for ( int set = 0; set < variant.Sets.Length; set++ )
		{
			if ( !variant.Sets[set].IsValid ) continue;

			var count = 0;
			foreach ( var resource in variant.ResourceSpan )
			{
				if ( resource.Set != set ) continue;
				if ( count == bindings.Length ) throw new InvalidOperationException( $"{variant} binds more than {bindings.Length} resources in set {set}" );

				var stage = set == ShaderAbi.FragmentSet ? variant.Pixel : variant.Compute ?? variant.Vertex;
				var value = Value( resource, attributes );
				bindings[count++] = resource.Kind switch
				{
					ShaderResourceKind.MaterialConstants => Constants( list, stage, resource.Binding, attributes, viewport ),
					ShaderResourceKind.ConstantBuffer when value is byte[] data => ConstantBuffer( list, resource.Binding, data, stage, resource.Name ),
					_ => Resource( resource, value ),
				};
			}

			list.SetBindings( set, variant.Sets[set], bindings[..count] );
		}
	}

	Binding Constants( CommandList list, ShaderStage stage, int binding, ShaderAttributes attributes, System.Numerics.Vector4 viewport )
	{
		var size = stage.MaterialBuffer.Size;
		var allocation = list.AllocateUpload( size, gpu.Capabilities.UniformAlignment );
		WriteConstants( allocation.Data[..size], stage, attributes, viewport );
		return Binding.Uniform( binding, allocation.Buffer, allocation.Offset, size );
	}

	/// <summary>
	/// A stage's material constants for a draw: the viewport, texture sizes and attributes over the material's values and the
	/// shader's defaults. What doesn't change from draw to draw (the material's values, features and defaults) is written once
	/// per stage and material version (<see cref="ConstantPlan"/>) and copied; only the draw's own variables are written.
	/// </summary>
	internal void WriteConstants( Span<byte> data, ShaderStage stage, ShaderAttributes attributes, System.Numerics.Vector4 viewport )
	{
		var material = Material;
		var plan = PlanFor( stage, material );
		var stable = attributes.Stable;

		if ( stable && plan.Image is { } image && image.Length == data.Length && ReferenceEquals( plan.ImageAttributes, attributes ) && plan.ImageAttributesVersion == attributes.ValuesVersion
			&& plan.ImageVersion == plan.Version && ReferenceEquals( plan.ImageFeatures, plan.Features ) && plan.ImageViewport == viewport )
		{
			image.CopyTo( data );
			return;
		}

		// Stage writes in scratch memory because mapped upload memory is write-combined and slow to read.
		if ( plan.Image is null || plan.Image.Length != data.Length ) plan.Image = new byte[data.Length];
		var written = plan.Image.AsSpan();
		plan.ImageAttributes = null;

		plan.Base.AsSpan( 0, Math.Min( plan.Base.Length, written.Length ) ).CopyTo( written );
		if ( written.Length > plan.Base.Length ) written[plan.Base.Length..].Clear();

		var features = material?.Features ?? default;
		var cacheable = stable;
		foreach ( var index in plan.PerDraw )
		{
			var variable = stage.MaterialConstants[index].Variable;
			float[] given;
			switch ( variable.Source )
			{
				case VariableSource.Viewport:
					given = scratch4;
					(given[0], given[1], given[2], given[3]) = (viewport.X, viewport.Y, viewport.Z, viewport.W);
					break;
				case VariableSource.InvViewportSize:
					given = scratch2;
					(given[0], given[1]) = (1 / viewport.Z, 1 / viewport.W);
					break;
				case VariableSource.Attribute:
					given = string.IsNullOrEmpty( variable.Attribute ) ? null : attributes.Get( variable.BindingId ) switch
					{
						float[] floats => floats,
						BindlessTexture bindless => SlotOf( bindless ),
						_ => null,
					};

					// A generic stage's combo read at run time (GenericCombos): the draw's combo, which its attributes' values
					// version doesn't follow, so the bytes aren't kept
					if ( given is null && variable.Name?.StartsWith( ShaderAbi.RuntimeComboPrefix, StringComparison.Ordinal ) == true )
					{
						cacheable = false;
						if ( attributes.GetCombo( variable.BindingId ) is { } combo )
						{
							given = scratch1;
							given[0] = combo;
						}
					}

					break;
				default:
					// A texture's size can change with no change to the attributes
					cacheable = false;
					given = TextureSize( stage, variable, attributes );
					break;
			}

			stage.WriteMaterialConstant( written, index, given, features );
		}

		written.CopyTo( data );
		if ( !cacheable ) return;
		(plan.ImageAttributes, plan.ImageAttributesVersion, plan.ImageVersion, plan.ImageFeatures, plan.ImageViewport) = (attributes, attributes.ValuesVersion, plan.Version, plan.Features, viewport);
	}

	readonly float[] scratch4 = new float[4], scratch2 = new float[2], scratch1 = new float[1];

	// A bindless texture's slot as an integer constant reads it: its sampled slot, or its storage one
	float[] SlotOf( BindlessTexture bindless )
	{
		var storage = bindless.Access == BindlessAccess.Storage;
		scratch1[0] = BindlessSlots is { } slots ? slots( bindless )
			: !bindless.OwnSlot ? -1
			: storage ? gpu.StorageIndex( bindless.Texture ) : gpu.BindlessIndex( bindless.Texture );
		return scratch1;
	}

	/// <summary>
	/// Resolves a bindless declaration's slot while a context dispatches (<see cref="GraphicsContext"/>, which owns the
	/// views of declared mip ranges); without one only a declaration of the texture's own slot reads a slot.
	/// </summary>
	internal Func<BindlessTexture, int> BindlessSlots { get; set; }

	/// <summary>
	/// A stage's material constants with a material, apart from the draw's own variables (<see cref="PerDraw"/>, left at their
	/// defaults in <see cref="Base"/>), for one version of the material.
	/// </summary>
	sealed class ConstantPlan
	{
		public byte[] Base;
		public int[] PerDraw;
		public int Version;
		public int[] Features;
		public ShaderStage Stage;
		public IDrawingMaterial Material;

		// What the last write made, and from what, where the draw's variables came from stable attributes
		public byte[] Image;
		public ShaderAttributes ImageAttributes;
		public int ImageAttributesVersion;
		public int ImageVersion;
		public int[] ImageFeatures;
		public System.Numerics.Vector4 ImageViewport;
	}

	static bool DrawnPerDraw( VariableSource source ) => source is VariableSource.Viewport or VariableSource.InvViewportSize or VariableSource.Attribute
		or VariableSource.TextureDimensions or VariableSource.InvTextureDimensions or VariableSource.TextureDimensionsLog2;

	readonly Dictionary<(ShaderStage Stage, IDrawingMaterial Material), ConstantPlan> planCache = new( new PlanKeyComparer() );

	sealed class PlanKeyComparer : IEqualityComparer<(ShaderStage Stage, IDrawingMaterial Material)>
	{
		public bool Equals( (ShaderStage Stage, IDrawingMaterial Material) a, (ShaderStage Stage, IDrawingMaterial Material) b ) => ReferenceEquals( a.Stage, b.Stage ) && ReferenceEquals( a.Material, b.Material );
		public int GetHashCode( (ShaderStage Stage, IDrawingMaterial Material) key ) => RuntimeHelpers.GetHashCode( key.Stage ) * 31 + RuntimeHelpers.GetHashCode( key.Material );
	}

	readonly ConstantPlan[] recentPlans = new ConstantPlan[4];
	int recentPlansNext;

	ConstantPlan PlanFor( ShaderStage stage, IDrawingMaterial material )
	{
		var version = material?.Version ?? 0;
		var features = material?.Features;
		foreach ( var recent in recentPlans )
		{
			if ( recent is not null && ReferenceEquals( recent.Stage, stage ) && ReferenceEquals( recent.Material, material ) && recent.Version == version && ReferenceEquals( recent.Features, features ) ) return recent;
		}

		if ( !planCache.TryGetValue( (stage, material), out var plan ) || plan.Version != version || !ReferenceEquals( plan.Features, features ) )
		{
			plan = FindPlan( stage, material );
			// Evicting all plans forces every active stage and material pair to rebuild.
			if ( planCache.Count >= 8192 ) planCache.Clear();
			planCache[(stage, material)] = plan;
		}

		(plan.Stage, plan.Material) = (stage, material);
		recentPlans[recentPlansNext] = plan;
		recentPlansNext = (recentPlansNext + 1) & 3;
		return plan;
	}

	// Plans by stage, for no material and for each material (kept as long as the material is)
	readonly Dictionary<ShaderStage, ConstantPlan> plainPlans = new();
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<IDrawingMaterial, Dictionary<ShaderStage, ConstantPlan>> materialPlans = new();

	ConstantPlan FindPlan( ShaderStage stage, IDrawingMaterial material )
	{
		var plans = material is null ? plainPlans : materialPlans.GetOrCreateValue( material );
		var version = material?.Version ?? 0;
		var features = material?.Features;
		if ( plans.TryGetValue( stage, out var plan ) && plan.Version == version && ReferenceEquals( plan.Features, features ) ) return plan;

		// A material whose values change every frame writes its plan again in place: no new arrays
		if ( plan is null )
		{
			plan = new ConstantPlan { Base = new byte[stage.MaterialBuffer.Size] };
			var perDraw = new List<int>();
			for ( int i = 0; i < stage.MaterialConstants.Length; i++ )
			{
				if ( DrawnPerDraw( stage.MaterialConstants[i].Variable.Source ) ) perDraw.Add( i );
			}

			plan.PerDraw = [.. perDraw];
		}

		plan.Version = version;
		plan.Features = features;
		plan.Base.AsSpan().Clear();
		for ( int i = 0; i < stage.MaterialConstants.Length; i++ )
		{
			var variable = stage.MaterialConstants[i].Variable;
			float[] given = null;
			if ( variable.Source is VariableSource.Material or VariableSource.MaterialAndExpression ) given = material?.Value( variable.Name );
			else if ( variable.Source == VariableSource.ShaderVersion && material is not null )
			{
				given = scratch1;
				given[0] = material.ShaderVersion;
			}

			stage.WriteMaterialConstant( plan.Base, i, given, features ?? default );
		}
		plans[stage] = plan;
		return plan;
	}

	/// <summary>
	/// Resolves a texture's dimensions, reciprocal dimensions or log2 dimensions from the variable's <c>SourceArg</c>.
	/// </summary>
	float[] TextureSize( ShaderStage stage, ShaderVariable variable, ShaderAttributes attributes )
	{
		var table = stage.Program.Variables;
		if ( variable.SourceIndex < 0 || variable.SourceIndex >= table.Length ) return null;

		var argument = table[variable.SourceIndex];
		var texture = attributes.Get( argument.BindingId ) as TextureHandle?;
		texture ??= Material?.Texture( argument.Name );
		if ( texture is not { IsValid: true } handle ) return null;

		var info = gpu.InfoOf( handle );
		float w = info.Width, h = info.Height, d = Math.Max( info.Depth, 1 ), m = info.Mips;

		// Into the drawer's scratch, read before the next constant is written
		var size = scratch4;
		(size[0], size[1], size[2], size[3]) = variable.Source switch
		{
			VariableSource.InvTextureDimensions => (1 / w, 1 / h, 1 / d, 1 / m),
			VariableSource.TextureDimensionsLog2 => (MathF.Log2( w ), MathF.Log2( h ), MathF.Log2( d ), m),
			_ => (w, h, d, m),
		};
		return size;
	}

	/// <summary>
	/// Returns the compiled constant buffer size rounded to 16 bytes, or zero if unknown. Prefer the named layout and
	/// fall back to the SPIR-V block at the binding.
	/// </summary>
	internal static int ReflectedSize( ShaderStage stage, int binding, string name )
	{
		if ( stage is null ) return 0;
		return reflectedSizes.GetValue( stage, static _ => new() ).GetOrAdd( (binding, name), static ( key, stage ) =>
		{
			var (binding, name) = key;

			// A compiled size of 0 is the compiler's "not known": the SPIR-V block's members say it then
			foreach ( var layout in stage.Program?.ConstantBuffers ?? [] )
			{
				if ( layout.Size > 0 && string.Equals( layout.Name, name, StringComparison.OrdinalIgnoreCase ) ) return (layout.Size + 15) & ~15;
			}

			foreach ( var block in stage.Reflection?.Blocks ?? [] )
			{
				if ( block.Binding != binding || block.Set >= ShaderAbi.BindlessSet || block.Members.Length == 0 ) continue;
				return (block.Members.Max( m => m.Offset + m.Size ) + 15) & ~15;
			}

			return 0;
		}, stage );
	}

	/// <summary>Uses the compiled buffer size when known, otherwise rounds <paramref name="given"/> up to 16 bytes.</summary>
	internal static int ConstantBufferSize( ShaderStage stage, int binding, string name, int given ) =>
		ReflectedSize( stage, binding, name ) is > 0 and var reflected ? reflected : (given + 15) & ~15;

	static readonly ConditionalWeakTable<ShaderStage, System.Collections.Concurrent.ConcurrentDictionary<(int, string), int>> reflectedSizes = new();

	Binding ConstantBuffer( CommandList list, int binding, byte[] data, ShaderStage stage, string name )
	{
		CheckConstantSize( stage, name, data.Length );
		var size = ConstantBufferSize( stage, binding, name, data.Length );
		var allocation = list.AllocateUpload( size, gpu.Capabilities.UniformAlignment );
		allocation.Data.Clear();
		data.AsSpan( 0, Math.Min( data.Length, size ) ).CopyTo( allocation.Data );
		return Binding.Uniform( binding, allocation.Buffer, allocation.Offset, size );
	}

	/// <summary>
	/// A draw's attributes as a material object's pass bindings: every named resource by name, and the material
	/// constants and constant buffers written into the frame's pass constants (or kept by content past the device's
	/// dynamic limit).
	/// </summary>
	[System.Diagnostics.Conditional( "DEBUG" )]
	void CheckConstantSize( ShaderStage stage, string name, int bytes ) => host?.CheckConstantSize( stage, name, bytes );

	sealed class AttributeBindings( ShaderDrawer drawer ) : PassBindings
	{
		public ShaderAttributes Attributes;
		public System.Numerics.Vector4 Viewport;

		public override float[] Floats( string attribute ) => Attributes.Get( attribute ) switch
		{
			float[] floats => floats,
			BindlessTexture bindless => drawer.SlotOf( bindless ),
			_ => null,
		};

		public override Binding Resolve( MaterialLayout layout, int set, int slot, in ShaderResource resource, ShaderStage stage, bool dynamic, out uint dynamicOffset )
		{
			dynamicOffset = 0;
			var value = drawer.Value( resource, Attributes );
			switch ( resource.Kind )
			{
				case ShaderResourceKind.MaterialConstants:
					{
						var size = stage.MaterialBuffer.Size;
						Span<byte> target = dynamic ? Space( size, out dynamicOffset ) : new byte[size];
						drawer.WriteConstants( target, stage, Attributes, Viewport );
						return Constants( resource, target, size, dynamic );
					}

				case ShaderResourceKind.ConstantBuffer when value is byte[] data:
					{
						drawer.CheckConstantSize( stage, resource.Name, data.Length );
						var size = ConstantBufferSize( stage, resource.Binding, resource.Name, data.Length );
						Span<byte> target = dynamic ? Space( size, out dynamicOffset ) : new byte[size];
						target.Clear();
						data.AsSpan( 0, Math.Min( data.Length, size ) ).CopyTo( target );
						return Constants( resource, target, size, dynamic );
					}

				case ShaderResourceKind.ConstantBuffer:
					{
						var placeholder = layout.Placeholder( set, slot );
						if ( dynamic ) placeholder.Type = BindingType.UniformBufferDynamic;
						return placeholder;
					}

				default:
					return drawer.Resource( resource, value, layout, set, slot );
			}
		}

		// The pass buffer the last Space went in, which Constants binds
		BufferHandle spaceBuffer;

		Span<byte> Space( int size, out uint offset )
		{
			var start = drawer.cache.TryAllocatePassConstants( size, out var data, out spaceBuffer );
			if ( start < 0 ) throw new InvalidOperationException( "Pass constant region is full" );
			offset = (uint)start;
			return data;
		}

		Binding Constants( in ShaderResource resource, ReadOnlySpan<byte> data, int size, bool dynamic )
		{
			var cache = drawer.cache;
			if ( dynamic ) return new Binding { Slot = resource.Binding, Type = BindingType.UniformBufferDynamic, Buffer = spaceBuffer, Size = size };
			return cache.MaterialConstants( resource.Binding, cache.KeepPassConstants( data, size ), size );
		}
	}
}
