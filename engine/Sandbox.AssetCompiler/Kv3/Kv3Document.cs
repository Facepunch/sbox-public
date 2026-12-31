using System;
using System.Collections.Generic;

namespace Sandbox;

public sealed class Kv3Document
{
	public Kv3Header Header { get; set; }
	public Kv3Value Root { get; set; }

	public Kv3Document( Kv3Header header, Kv3Value root )
	{
		ArgumentNullException.ThrowIfNull( header );
		ArgumentNullException.ThrowIfNull( root );

		Header = header;
		Root = root;
	}

	public bool SemanticEquals( Kv3Document other )
	{
		if ( other is null )
			return false;

		return Header.SemanticEquals( other.Header ) && Root.SemanticEquals( other.Root );
	}
}

public sealed class Kv3Header
{
	public string EncodingName { get; set; }
	public string EncodingVersion { get; set; }
	public string FormatName { get; set; }
	public string FormatVersion { get; set; }

	/// <summary>Plain text kv3 with no particular format, what tools write their own sources as.</summary>
	public static Kv3Header Generic => new( "text", "e21c7f3c-8a33-41c5-9977-a76d3a32aa0d", "generic", "7412167c-06e9-4698-aff2-e63eb59037e7" );

	public Kv3Header( string encodingName, string encodingVersion, string formatName, string formatVersion )
	{
		EncodingName = RequireNonEmpty( encodingName, nameof( encodingName ) );
		EncodingVersion = RequireNonEmpty( encodingVersion, nameof( encodingVersion ) );
		FormatName = RequireNonEmpty( formatName, nameof( formatName ) );
		FormatVersion = RequireNonEmpty( formatVersion, nameof( formatVersion ) );
	}

	internal bool SemanticEquals( Kv3Header other )
	{
		if ( other is null )
			return false;

		return string.Equals( EncodingName, other.EncodingName, StringComparison.Ordinal ) &&
			string.Equals( EncodingVersion, other.EncodingVersion, StringComparison.Ordinal ) &&
			string.Equals( FormatName, other.FormatName, StringComparison.Ordinal ) &&
			string.Equals( FormatVersion, other.FormatVersion, StringComparison.Ordinal );
	}

	private static string RequireNonEmpty( string value, string paramName )
	{
		ArgumentNullException.ThrowIfNull( value );

		if ( string.IsNullOrWhiteSpace( value ) )
			throw new ArgumentException( "Value cannot be empty.", paramName );

		return value;
	}
}

public enum Kv3ValueKind
{
	Null,
	Boolean,
	Int64,
	UInt64,
	Double,
	String,
	Array,
	Object,
	Typed,
	Blob
}

public abstract class Kv3Value
{
	protected Kv3Value( Kv3ValueKind kind )
	{
		Kind = kind;
	}

	public Kv3ValueKind Kind { get; }

	public abstract bool SemanticEquals( Kv3Value other );

	public abstract Kv3Value Clone();

	public static implicit operator Kv3Value( bool value ) => new Kv3BooleanValue( value );
	public static implicit operator Kv3Value( int value ) => new Kv3IntValue( value );
	public static implicit operator Kv3Value( long value ) => new Kv3IntValue( value );
	public static implicit operator Kv3Value( uint value ) => new Kv3UIntValue( value );
	public static implicit operator Kv3Value( ulong value ) => new Kv3UIntValue( value );
	public static implicit operator Kv3Value( float value ) => new Kv3DoubleValue( value );
	public static implicit operator Kv3Value( double value ) => new Kv3DoubleValue( value );
	public static implicit operator Kv3Value( string value ) => new Kv3StringValue( value ?? "" );
	public static implicit operator Kv3Value( byte[] value ) => new Kv3BlobValue( value );
}

public sealed class Kv3NullValue : Kv3Value
{
	public static Kv3NullValue Instance { get; } = new();

	private Kv3NullValue() : base( Kv3ValueKind.Null )
	{
	}

	public override bool SemanticEquals( Kv3Value other ) => other is Kv3NullValue;

	public override Kv3Value Clone() => this;
}

public sealed class Kv3BooleanValue : Kv3Value
{
	public bool Value { get; set; }

	public Kv3BooleanValue( bool value ) : base( Kv3ValueKind.Boolean )
	{
		Value = value;
	}

	public override bool SemanticEquals( Kv3Value other ) => other is Kv3BooleanValue value && Value == value.Value;

	public override Kv3Value Clone() => new Kv3BooleanValue( Value );
}

public sealed class Kv3IntValue : Kv3Value
{
	public long Value { get; set; }

	public Kv3IntValue( long value ) : base( Kv3ValueKind.Int64 )
	{
		Value = value;
	}

	public override bool SemanticEquals( Kv3Value other ) => other is Kv3IntValue value && Value == value.Value;

	public override Kv3Value Clone() => new Kv3IntValue( Value );
}

public sealed class Kv3UIntValue : Kv3Value
{
	public ulong Value { get; set; }

	public Kv3UIntValue( ulong value ) : base( Kv3ValueKind.UInt64 )
	{
		Value = value;
	}

	public override bool SemanticEquals( Kv3Value other ) => other is Kv3UIntValue value && Value == value.Value;

	public override Kv3Value Clone() => new Kv3UIntValue( Value );
}

public sealed class Kv3DoubleValue : Kv3Value
{
	public double Value { get; set; }

	public Kv3DoubleValue( double value ) : base( Kv3ValueKind.Double )
	{
		Value = value;
	}

	public override bool SemanticEquals( Kv3Value other )
	{
		return other is Kv3DoubleValue value &&
			BitConverter.DoubleToInt64Bits( Value ) == BitConverter.DoubleToInt64Bits( value.Value );
	}

	public override Kv3Value Clone() => new Kv3DoubleValue( Value );
}

public sealed class Kv3StringValue : Kv3Value
{
	public string Value { get; set; }

	public Kv3StringValue( string value ) : base( Kv3ValueKind.String )
	{
		Value = value ?? throw new ArgumentNullException( nameof( value ) );
	}

	public override bool SemanticEquals( Kv3Value other ) => other is Kv3StringValue value && string.Equals( Value, value.Value, StringComparison.Ordinal );

	public override Kv3Value Clone() => new Kv3StringValue( Value );
}

public sealed class Kv3ArrayValue : Kv3Value, IEnumerable<Kv3Value>
{
	public void Add( Kv3Value value ) => Values.Add( value );

	IEnumerator<Kv3Value> IEnumerable<Kv3Value>.GetEnumerator() => Values.GetEnumerator();

	System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => Values.GetEnumerator();

	public List<Kv3Value> Values { get; } = [];

	public Kv3ArrayValue() : base( Kv3ValueKind.Array )
	{
	}

	public Kv3ArrayValue( IEnumerable<Kv3Value> values ) : this()
	{
		foreach ( var value in values )
		{
			ArgumentNullException.ThrowIfNull( value );
			Values.Add( value );
		}
	}

	public override bool SemanticEquals( Kv3Value other )
	{
		if ( other is not Kv3ArrayValue value || Values.Count != value.Values.Count )
			return false;

		for ( var i = 0; i < Values.Count; i++ )
		{
			if ( !Values[i].SemanticEquals( value.Values[i] ) )
				return false;
		}

		return true;
	}

	public override Kv3Value Clone()
	{
		var clone = new Kv3ArrayValue();
		foreach ( var value in Values )
			clone.Values.Add( value.Clone() );

		return clone;
	}
}

public sealed class Kv3ObjectValue : Kv3Value, IEnumerable<Kv3Member>
{
	public void Add( string name, Kv3Value value ) => Members.Add( new Kv3Member( name, value ) );

	IEnumerator<Kv3Member> IEnumerable<Kv3Member>.GetEnumerator() => Members.GetEnumerator();

	System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => Members.GetEnumerator();

	public List<Kv3Member> Members { get; } = [];

	public Kv3ObjectValue() : base( Kv3ValueKind.Object )
	{
	}

	public Kv3ObjectValue( IEnumerable<Kv3Member> members ) : this()
	{
		foreach ( var member in members )
		{
			ArgumentNullException.ThrowIfNull( member );
			Members.Add( member );
		}
	}

	public override bool SemanticEquals( Kv3Value other )
	{
		if ( other is not Kv3ObjectValue value || Members.Count != value.Members.Count )
			return false;

		for ( var i = 0; i < Members.Count; i++ )
		{
			if ( !Members[i].SemanticEquals( value.Members[i] ) )
				return false;
		}

		return true;
	}

	public override Kv3Value Clone()
	{
		var clone = new Kv3ObjectValue();
		foreach ( var member in Members )
			clone.Members.Add( new Kv3Member( member.Name, member.Value.Clone() ) );

		return clone;
	}

	// First member with this exact (ordinal) name, or null.
	public Kv3Member Find( string name )
	{
		foreach ( var member in Members )
		{
			if ( string.Equals( member.Name, name, StringComparison.Ordinal ) )
				return member;
		}

		return null;
	}
}

public sealed class Kv3TypedValue : Kv3Value
{
	public string TypeName { get; set; }
	public List<string> Flags { get; } = [];
	public Kv3Value Value { get; set; }

	public Kv3TypedValue( string typeName, Kv3Value value ) : base( Kv3ValueKind.Typed )
	{
		TypeName = RequireIdentifier( typeName, nameof( typeName ) );
		Value = value ?? throw new ArgumentNullException( nameof( value ) );
	}

	public Kv3TypedValue( string typeName, IEnumerable<string> flags, Kv3Value value ) : this( typeName, value )
	{
		foreach ( var flag in flags )
		{
			Flags.Add( RequireIdentifier( flag, nameof( flags ) ) );
		}
	}

	public override bool SemanticEquals( Kv3Value other )
	{
		if ( other is not Kv3TypedValue value )
			return false;

		if ( !string.Equals( TypeName, value.TypeName, StringComparison.Ordinal ) )
			return false;

		if ( Flags.Count != value.Flags.Count )
			return false;

		for ( var i = 0; i < Flags.Count; i++ )
		{
			if ( !string.Equals( Flags[i], value.Flags[i], StringComparison.Ordinal ) )
				return false;
		}

		return Value.SemanticEquals( value.Value );
	}

	public override Kv3Value Clone() => new Kv3TypedValue( TypeName, Flags, Value.Clone() );

	private static string RequireIdentifier( string value, string paramName )
	{
		ArgumentNullException.ThrowIfNull( value );
		value = value.Trim();

		if ( value.Length == 0 )
			throw new ArgumentException( "Value cannot be empty.", paramName );

		return value;
	}
}

public sealed class Kv3Member
{
	public string Name { get; set; }
	public Kv3Value Value { get; set; }

	public Kv3Member( string name, Kv3Value value )
	{
		Name = name ?? throw new ArgumentNullException( nameof( name ) );
		Value = value ?? throw new ArgumentNullException( nameof( value ) );
	}

	internal bool SemanticEquals( Kv3Member other )
	{
		if ( other is null )
			return false;

		return string.Equals( Name, other.Name, StringComparison.Ordinal ) && Value.SemanticEquals( other.Value );
	}
}

/// <summary>Raw bytes, which compiled data holds outside its values.</summary>
public sealed class Kv3BlobValue : Kv3Value
{
	public byte[] Value { get; set; }

	public Kv3BlobValue( byte[] value ) : base( Kv3ValueKind.Blob )
	{
		Value = value ?? throw new ArgumentNullException( nameof( value ) );
	}

	public override bool SemanticEquals( Kv3Value other ) => other is Kv3BlobValue value && Value.AsSpan().SequenceEqual( value.Value );

	public override Kv3Value Clone() => new Kv3BlobValue( [.. Value] );
}
