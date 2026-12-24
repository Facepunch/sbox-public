using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace Sandbox.ModelDoc.Schema;

public sealed class ModelDocSchema
{
	public IReadOnlyList<ModelDocNodeSchema> Nodes { get; }

	private readonly ReadOnlyDictionary<string, ModelDocNodeSchema> _byClassName;
	private readonly ReadOnlyDictionary<string, ModelDocNodeSchema> _bySerializedName;

	// Legacy animation graph data has no schema here; it still compiles and is preserved untouched.
	public static IReadOnlySet<string> LegacyAnimationLists { get; } =
		new HashSet<string>( ["AnimationList", "IKData", "PoseParamList"], StringComparer.Ordinal );

	public ModelDocSchema( IReadOnlyList<ModelDocNodeSchema> nodes )
	{
		Nodes = nodes;

		_byClassName = new ReadOnlyDictionary<string, ModelDocNodeSchema>( nodes.ToDictionary( n => n.ClassName, StringComparer.Ordinal ) );
		_bySerializedName = new ReadOnlyDictionary<string, ModelDocNodeSchema>( nodes.ToDictionary( n => n.SerializedName, StringComparer.Ordinal ) );
	}

	public ModelDocNodeSchema GetByClassName( string className )
	{
		if ( !_byClassName.TryGetValue( className, out var node ) )
			throw new KeyNotFoundException( $"No ModelDoc node schema registered for class '{className}'." );

		return node;
	}

	public bool TryGetBySerializedName( string serializedName, out ModelDocNodeSchema node ) => _bySerializedName.TryGetValue( serializedName, out node );

	// From className up to the root, inclusive.
	public IEnumerable<ModelDocNodeSchema> GetBaseChain( string className )
	{
		var current = GetByClassName( className );

		while ( true )
		{
			yield return current;

			if ( current.BaseClassName.Length == 0 )
				yield break;

			current = GetByClassName( current.BaseClassName );
		}
	}

	// Base first, in declaration order. A derived class may redeclare a base key.
	public IEnumerable<ModelDocAttributeSchema> GetInheritedAttributes( string className )
	{
		return GetBaseChain( className ).Reverse().SelectMany( n => n.Attributes );
	}
}
