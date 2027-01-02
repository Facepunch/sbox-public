using Breen;

namespace Sandbox;

internal sealed partial class TypeLibraryScriptResolver
{
	private IReadOnlyList<TypeDescription> indexedCatalog;
	private TypeNameIndex typeNames;
	private TypeNameIndex attributeNames;

	internal void ClearTypeNames()
	{
		indexedCatalog = null;
		typeNames = null;
		attributeNames = null;
	}

	/// <summary>
	/// Keeps the ordinary and attribute name indexes for the current resolver/catalog generation. The existing catalog snapshot
	/// changes on registration or removal; changing incoming assemblies also clears this index.
	/// No script-supplied query names or missing-name results are retained.
	/// </summary>
	private TypeNameIndex GetTypeNames( IReadOnlyList<TypeDescription> catalog, ResolveFilter filter )
	{
		if ( !ReferenceEquals( indexedCatalog, catalog ) )
		{
			ClearTypeNames();
			indexedCatalog = catalog;
		}

		bool attributesOnly = filter switch
		{
			ResolveFilter.AnyType => false,
			ResolveFilter.Attribute => true,
			_ => throw new ArgumentOutOfRangeException( nameof( filter ), filter, "Unsupported type lookup filter." )
		};
		ref var index = ref (attributesOnly ? ref attributeNames : ref typeNames);
		if ( index is not null )
		{
			return index;
		}

		var registered = incomingAssemblyNames.Count == 0 ? catalog : catalog
			.Where( type => !incomingAssemblyNames.Contains( type.TargetType.Assembly.GetName().Name ) ).ToArray();
		IEnumerable<Type> incoming = incomingTypes;
		if ( attributesOnly )
		{
			// An ordinary class or enum named Group cannot be applied to a declaration.
			incoming = incoming.Where( type => filter.Matches( type ) );
			registered = registered.Where( entry => filter.Matches( entry.TargetType ) ).ToArray();
		}
		var types = incoming.Concat( registered.Select( entry => entry.TargetType ) );
		types = types.Concat( attributesOnly ? ScriptFrameworkApi.Types.Where( type => filter.Matches( type ) ) : ScriptFrameworkApi.Types );
		return index = new TypeNameIndex( types.ToArray(), registered );
	}

	/// <summary>
	/// Indexes exact names first. A short name can select a top-level or nested type only when it is unique at that priority.
	/// Only supplied types participate; walking a nested name cannot discover unregistered CLR types.
	/// </summary>
	private sealed class TypeNameIndex
	{
		private readonly Dictionary<string, Type> names;
		private readonly Dictionary<string, Type> conflicts = new( StringComparer.Ordinal );
		private readonly Dictionary<(Type Owner, string Name), Type> nested;
		private readonly Dictionary<string, (Type Type, int Order)> catalogNames;
		private readonly List<(TypeDescription Description, int Order)> catalogAliases = new();

		internal TypeNameIndex( Type[] types, IReadOnlyList<TypeDescription> registered )
		{
			int qualifiedAliases = 0;
			int publicNested = 0;
			foreach ( var type in types )
			{
				qualifiedAliases += type.FullName.Contains( '+' ) ? 1 : 0;
				publicNested += type.IsNestedPublic ? 1 : 0;
			}

			// At most one full name, one simple name and one normalized name per type. Reserve once
			// rather than repeatedly growing large dictionaries during every catalog publication.
			names = new( types.Length * 2 + qualifiedAliases, StringComparer.Ordinal );
			nested = new( publicNested );

			foreach ( var type in types )
			{
				names.TryAdd( type.FullName, type );
				names.TryAdd( type.FullName.Replace( '+', '.' ), type );
				if ( type.IsNestedPublic )
				{
					nested.TryAdd( (type.DeclaringType, type.Name), type );
				}
			}

			foreach ( var type in types )
			{
				if ( !type.IsNested )
				{
					AddShortName( type );
				}
			}

			foreach ( var type in types )
			{
				if ( type.IsNested )
				{
					AddShortName( type );
				}
			}

			catalogNames = new( registered.Count * 2, StringComparer.OrdinalIgnoreCase );
			var order = 0;
			foreach ( var description in registered )
			{
				var entry = (description.TargetType, order);
				catalogNames.TryAdd( description.FullName, entry );
				catalogNames.TryAdd( description.Name, entry );
				catalogNames.TryAdd( description.ClassName, entry );
				if ( description.Aliases.Length > 0 )
					catalogAliases.Add( (description, order) );
				order++;
			}
		}

		private void AddShortName( Type type )
		{
			if ( names.TryAdd( type.Name, type ) )
			{
				return;
			}

			var first = names[type.Name];
			if ( first.IsNested == type.IsNested && first.FullName != type.FullName && first.FullName != type.Name )
			{
				conflicts.TryAdd( type.Name, type );
			}
		}

		internal Type FindExact( string name )
		{
			var type = names.GetValueOrDefault( name );
			return type is not null && (type.FullName == name || MatchesCSharpName( type.FullName, name )) ? type : null;
		}

		internal Type Find( string name )
		{
			var type = names.GetValueOrDefault( name );
			if ( conflicts.TryGetValue( name, out var other ) )
			{
				throw new Breen.ScriptException( "SCR_TYPE_AMBIGUOUS", $"Type name '{name}' is ambiguous between '{type.FullName}' and '{other.FullName}'. Use a qualified type name." );
			}
			return type;
		}

		internal Type FindExplicitAlias( string name )
		{
			// An editor alias such as "color" must not hide the CLR spelling Color.
			if ( names.ContainsKey( name ) )
			{
				return null;
			}
			foreach ( var (description, _) in catalogAliases )
			{
				foreach ( var alias in description.Aliases )
				{
					if ( string.Equals( name, alias, StringComparison.OrdinalIgnoreCase ) )
					{
						return description.TargetType;
					}
				}
			}
			return null;
		}
		internal Type FindNested( Type owner, string name ) => nested.GetValueOrDefault( (owner, name) );

		internal Type FindCatalogName( string name )
		{
			var match = catalogNames.GetValueOrDefault( name );
			// Alias values can be edited in place. Read them live in the original catalog order.
			foreach ( var (description, order) in catalogAliases )
			{
				if ( match.Type is not null && order >= match.Order ) break;
				foreach ( var alias in description.Aliases )
				{
					if ( string.Equals( name, alias, StringComparison.OrdinalIgnoreCase ) )
						return description.TargetType;
				}
			}
			return match.Type;
		}
	}
}
