using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler;

/// <summary>KV3 data with a type of its own ("generic_data_type"), kept as it is.</summary>
sealed class GenericDataCompiler : TypeCompiler
{
	const string TypeKey = "generic_data_type";

	public override string Identifier => "CompileGenericData";

	public override string Extension => "vdata";

	public override IReadOnlyList<(string Name, uint Version)> Versions { get; } = [("KV3 Compiler Version", 1)];

	public override void Compile( CompileContext context )
	{
		if ( context.Describing ) return;

		var root = Kv3Source.Read( context.ReadSource() );
		var type = root.GetString( TypeKey );
		if ( type.Length == 0 ) throw new CompileException( $"Generic data must have a '{TypeKey}' key" );

		context.SetEditData( TypeKey, type );
		context.WriteData( FixReferences( root ) );
	}

	/// <summary>Resources are named in one way, however the source spells them.</summary>
	internal static Kv3Value FixReferences( Kv3Value value ) => value switch
	{
		Kv3TypedValue typed when Kv3Format.IsResource( typed ) && typed.Untyped() is Kv3StringValue name => Kv3Format.Resource( ResourceNames.Fix( name.Value ) ),
		Kv3TypedValue typed => new Kv3TypedValue( typed.TypeName, typed.Flags, FixReferences( typed.Value ) ),
		Kv3ArrayValue array => new Kv3ArrayValue( [.. array.Values.Select( FixReferences )] ),
		Kv3ObjectValue data => new Kv3ObjectValue( [.. data.Members.Select( x => new Kv3Member( x.Name, FixReferences( x.Value ) ) )] ),
		_ => value,
	};
}

/// <summary>Resources to load together: a list of names, or lists that load one after another.</summary>
sealed class ManifestCompiler : TypeCompiler
{
	const string ListKey = "resourceManifest";

	public override string Identifier => "CompileResourceManifest";

	public override string Extension => "vrman";

	public override IReadOnlyList<(string Name, uint Version)> Versions { get; } = [("Manifest Compiler Version", 2)];

	public override void Compile( CompileContext context )
	{
		if ( context.Describing ) return;
		var root = Kv3Source.Read( context.ReadSource() );
		if ( !root.Has( ListKey ) ) throw new CompileException( $"Expected key '{ListKey}'" );
		var items = root.GetArray( ListKey );

		var nested = items.Count( x => x.Untyped() is Kv3ArrayValue );
		if ( nested > 0 && nested < items.Count ) throw new CompileException( "Can't mix groups and resource names" );

		var groups = (nested > 0 ? items.Select( x => x.Items() ) : items.Count > 0 ? [items] : [])
			.Select( group => group.Select( x => x.Untyped() is Kv3StringValue name ? context.AddReference( name.Value ) : throw new CompileException( "A manifest lists resource names" ) )
				.Where( x => x.Length > 0 ).Distinct().ToArray() )
			.ToArray();

		context.ResourceVersion = 1;
		var data = context.Data;
		data.Allocate( 8 );
		var start = data.Allocate( groups.Length * 8, 4 );
		data.SetArray( 0, start, groups.Length );
		for ( var i = 0; i < groups.Length; i++ )
		{
			var names = data.Allocate( groups[i].Length * 4, 4 );
			data.SetArray( start + i * 8, names, groups[i].Length );
			for ( var j = 0; j < groups[i].Length; j++ ) data.SetString( names + j * 4, groups[i][j] );
		}
	}
}
