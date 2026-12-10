using Breen;
using Sandbox.Internal;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Sandbox;

/// <summary>
/// Supplies the current context's exposed metadata. Breen owns binding and overload resolution.
/// </summary>
internal sealed partial class TypeLibraryScriptResolver( TypeLibrary library ) : Breen.IScriptTypeResolver, Breen.IEditorMetadata
{
	private IReadOnlyList<Assembly> incomingAssemblies = [];
	private Type[] incomingTypes = [];
	private HashSet<string> incomingAssemblyNames = [];

	/// <summary>
	/// Supplies real incoming user types while preparing a shared native and script hotload,
	/// before their normal catalog registration callbacks can run.
	/// </summary>
	internal IReadOnlyList<Assembly> IncomingAssemblies
	{
		get => incomingAssemblies;
		set
		{
			var types = value.SelectMany( assembly => assembly.GetTypes() )
				.Where( type => !type.IsAssignableTo( typeof( Delegate ) ) ).ToArray();
			incomingAssemblyNames = value.Select( assembly => assembly.GetName().Name ).ToHashSet();
			incomingTypes = types;
			incomingAssemblies = value;
			typeNames = null;
			attributeNames = null;
			indexedCatalog = null;
		}
	}

	private bool IsIncoming( Type type ) => type is not null && incomingAssemblies.Contains( type.Assembly );

	/// <summary>
	/// Allows registered bases to expose their normal protected extension points.
	/// </summary>
	public void GetBaseMembers( Type type, List<MemberInfo> members )
	{
		var description = library.GetType( type );
		if ( (description is null && !IsIncoming( type )) || !IsDerivable( type ) )
			return;

		var start = members.Count;

		members.AddRange( GetGeneratedBaseMethods( type ) );

		// Every accessible constructor, so a script can name one with base( ... ) when the base has no
		// parameterless constructor, as GameObjectSystem does not.
		members.AddRange( type.GetConstructors( BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance )
			.Where( constructor => constructor.IsPublic || constructor.IsFamily )
			.Where( IsExposedConstructor ) );

		// Public properties already arrive through GetMembers. Only add protected-only properties here,
		// otherwise live module metadata contains duplicate entries for the same inherited property.
		members.AddRange( GetExposedMembers( type ).Where( IsScriptSafe ).Where( member => member is
			MethodInfo { IsFamily: true } or FieldInfo { IsFamily: true }
			|| member is PropertyInfo property
				&& (property.GetMethod?.IsFamily == true || property.SetMethod?.IsFamily == true)
				&& property.GetMethod?.IsPublic != true && property.SetMethod?.IsPublic != true ) );
		RemoveDenied( members, start );
	}

	/// <summary>
	/// Supplies the same update subscriptions as the C# component generator.
	/// </summary>
	public IEnumerable<Type> GetMarkerInterfaces( Type baseType, IReadOnlySet<string> overrides )
	{
		if ( !baseType.IsAssignableTo( typeof( Component ) ) )
			yield break;

		if ( overrides.Contains( "OnUpdate" ) )
			yield return typeof( IUpdateSubscriber );

		if ( overrides.Contains( "OnFixedUpdate" ) )
			yield return typeof( IFixedUpdateSubscriber );

		if ( overrides.Contains( "OnPreRender" ) )
			yield return typeof( IPreRenderSubscriber );
	}

	/// <summary>
	/// Resolves an exact CLR name, C# name, or explicit host alias before Breen tries imports.
	/// </summary>
	public Type ResolveType( string name, ResolveFilter filter = ResolveFilter.AnyType )
	{
		if ( ResolveGeneratedType( name, filter ) is { } generated )
		{
			return generated;
		}

		// Networking attributes must use the same C# names as code generation.
		// A catalog alias could otherwise attach the attribute without generating its wrapper.
		var names = GetTypeNames( library.GetTypes( (Type)null ), filter );
		var type = names.FindExact( name ) ?? names.FindExplicitAlias( name );
		if ( filter == ResolveFilter.AnyType && type is null && name.Contains( '.' ) )
		{
			type = ResolveCompatibilityType( names, name );
		}
		return IsNetworkingAttribute( type ) || IsHardBlocked( type ) ? null : RedirectFrameworkType( type );
	}

	/// <summary>
	/// Selects the catalog index for this filter before resolving short names or diagnosing ambiguity.
	/// </summary>
	public Type ResolveTypeFallback( string name, ResolveFilter filter = ResolveFilter.AnyType )
	{
		var type = ResolveCatalogType( name, filter );
		return IsNetworkingAttribute( type ) || IsHardBlocked( type ) ? null : RedirectFrameworkType( type );
	}

	// Match the addon compiler when scripts construct a reader or a compression stream.
	private static Type RedirectFrameworkType( Type type )
	{
		if ( type == typeof( System.IO.BinaryReader ) )
		{
			return typeof( SafeBinaryReader );
		}

		if ( type == typeof( System.IO.StreamReader ) )
		{
			return typeof( SafeStreamReader );
		}

		if ( type == typeof( System.IO.Compression.GZipStream ) )
		{
			return typeof( SafeGZipStream );
		}

		if ( type == typeof( System.IO.Compression.DeflateStream ) )
		{
			return typeof( SafeDeflateStream );
		}

		if ( type == typeof( System.IO.Compression.ZipArchive ) )
		{
			return typeof( SafeZipArchive );
		}

		return type;
	}

	private Type ResolveCatalogType( string name, ResolveFilter filter )
	{
		var catalog = library.GetTypes( (Type)null );
		var names = GetTypeNames( catalog, filter );
		if ( names.Find( name ) is { } exact )
		{
			return exact;
		}

		if ( names.FindCatalogName( name ) is { } alias )
		{
			return alias;
		}

		// Resolve the outer name first, then walk only its registered public nested types.
		// Matching a suffix alone could select a type from a different namespace or owner.
		for ( var separator = name.LastIndexOf( '.' ); separator > 0; separator = name.LastIndexOf( '.', separator - 1 ) )
		{
			var outerName = name[..separator];
			var owner = names.Find( outerName ) ?? names.FindCatalogName( outerName );
			if ( owner is null )
			{
				continue;
			}

			foreach ( var part in name[(separator + 1)..].Split( '.' ) )
			{
				owner = names.FindNested( owner, part );
				if ( owner is null )
				{
					return null;
				}
			}

			return owner;
		}

		// Compatibility names here identify ordinary CLR types. Generated attributes were resolved by exact name.
		return filter == ResolveFilter.AnyType ? ResolveCompatibilityType( names, name ) : null;
	}

	private static Type ResolveCompatibilityType( TypeNameIndex names, string name )
	{
		// Match the addon compiler's redirect only while the safe wrapper is registered.
		if ( name is "StringBuilder" or "System.Text.StringBuilder" && names.FindExact( typeof( SafeStringBuilder ).FullName ) == typeof( SafeStringBuilder ) )
		{
			return typeof( SafeStringBuilder );
		}

		// Callback, async and catch declarations need these types, but their members and constructors
		// still require catalog approval. In particular, naming Exception must not expose TargetSite.
		return name switch
		{
			"Exception" or "System.Exception" => typeof( Exception ),
			"Task" or "System.Threading.Tasks.Task" => typeof( Task ),
			"Task`1" or "System.Threading.Tasks.Task`1" => typeof( Task<> ),
			_ => null
		};
	}

	/// <summary>
	/// Compares the nested C# spelling without allocating a replaced full-name string for every candidate.
	/// Keep the comparison ordinal and normalize only CLR nesting separators, as the original lookup did.
	/// </summary>
	private static bool MatchesCSharpName( string fullName, string name )
	{
		if ( fullName.Length != name.Length )
		{
			return false;
		}

		for ( int i = 0; i < fullName.Length; i++ )
		{
			if ( (fullName[i] == '+' ? '.' : fullName[i]) != name[i] )
			{
				return false;
			}
		}

		return true;
	}

	/// <inheritdoc />
	public string GetDescription( MemberInfo member ) => library.GetType( member.DeclaringType )?.Members
		.FirstOrDefault( x => x.MemberInfo == member )?.Description;

	/// <inheritdoc />
	public IEnumerable<Breen.EditorType> GetTypes() => library.GetTypes()
		.Select( type => type.ToBreenEditorType() )
		.Concat( ScriptFrameworkApi.Types.Select( type => new Breen.EditorType( type.Name, RedirectFrameworkType( type ) ) ) )
		.DistinctBy( entry => entry.Type )
		.OrderBy( entry => entry.Name, StringComparer.Ordinal );

	// Reflected member suggestions are derived by Breen from the same catalog used for execution.
	IEnumerable<Breen.EditorMember> Breen.IEditorMetadata.GetMembers( Type type, bool isStatic ) => [];

	/// <summary>
	/// Supplies public members only; protected extension points are supplied separately for derived script classes.
	/// </summary>
	public void GetMembers( Type type, List<MemberInfo> members )
	{
		var start = members.Count;
		GetGeneratedMembers( type, members );
		ScriptFrameworkApi.AddMembers( type, members );

		// These are callback contracts, not reflected runtime APIs. Grant only closed, safe Invoke
		// signatures without registering Delegate's reflection members or pointer constructors.
		var definition = type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : type;
		if ( !type.ContainsGenericParameters && ScriptFrameworkApi.CallbackTypes.Contains( definition ) )
		{
			var invoke = type.GetMethod( nameof( Action.Invoke ) );
			if ( IsScriptSafe( invoke ) && !members.Contains( invoke ) )
			{
				members.Add( invoke );
			}
		}

		// TypeLibrary omits common object methods to keep discovery tidy. Scripts can use them
		// on every receiver, including unregistered return types and incoming hotload types.
		var objectMethods = type.GetMethods( BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy )
			.Where( method => method.Name is "ToString" or "Equals" or "GetHashCode" )
			.Where( IsScriptSafe ).ToArray();

		// Native APIs can return private implementations of public base classes and interfaces.
		// Use the nearest registered base contract without exposing implementation-only members.
		var contract = type;
		while ( !IsIncoming( contract ) && library.GetType( contract ) is null && contract.BaseType is { } baseType )
		{
			contract = baseType;
		}

		var directMembers = GetExposedMembers( contract ).Where( IsPublicMember )
			.Concat( members ).Concat( objectMethods ).Select( MemberKey ).ToHashSet();
		var interfaceProperties = new HashSet<(MethodInfo Getter, MethodInfo Setter)>();
		foreach ( var owner in type.GetInterfaces().Prepend( contract ) )
		{
			foreach ( var member in GetExposedMembers( owner, type ).Where( IsPublicMember ) )
			{
				// A concrete public API wins over an interface member with the same name, as in C#.
				// Explicit interface implementations remain available when there is no direct API.
				if ( owner != contract && directMembers.Contains( MemberKey( member ) ) )
				{
					continue;
				}

				// TypeLibrary stores generic definitions; bind their approved members to the
				// actual receiver type (for example List<int>, rather than List<T>).
				var info = member;
				if ( owner.IsConstructedGenericType && info.DeclaringType.ContainsGenericParameters )
				{
					info = owner.GetMemberWithSameMetadataDefinitionAs( info );
				}

				if ( IsScriptSafe( info ) && !members.Contains( info ) )
				{
					// ICollection<T> and IReadOnlyCollection<T> can expose the same Count implementation.
					// Keep distinct explicit implementations, but don't offer the same property twice.
					if ( owner.IsInterface && !type.IsInterface && !type.ContainsGenericParameters && info is PropertyInfo property )
					{
						var implementation = GetInterfacePropertyImplementation( type, owner, property );
						if ( implementation != default && !interfaceProperties.Add( implementation ) )
							continue;
					}

					members.Add( info );
				}
			}
		}

		foreach ( var method in objectMethods )
		{
			// A framework contract may already supply the virtual slot (e.g. EqualityComparer<T>.Equals).
			// Calling the base declaration dispatches to the same override on this receiver.
			if ( !members.Contains( method ) && !(method.IsVirtual && HasVirtualSlot( members, method.GetBaseDefinition() )) )
			{
				members.Add( method );
			}
		}

		// Constructors are not stored in TypeDescription.Members, but still require its member approval.
		if ( !type.IsByRefLike && (IsIncoming( type ) || library.GetType( type ) is not null) )
		{
			members.AddRange( type.GetConstructors().Where( IsExposedConstructor ) );
		}

		RemoveDenied( members, start );
	}

	private static void RemoveDenied( List<MemberInfo> members, int start )
	{
		for ( var i = members.Count - 1; i >= start; i-- )
		{
			if ( IsDenied( members[i] ) )
				members.RemoveAt( i );
		}
	}

	/// <summary>
	/// Applies catalog approval and script signature safety to direct and base constructor calls.
	/// Incoming user types retain their constructors before catalog registration during hotload.
	/// </summary>
	private bool IsExposedConstructor( ConstructorInfo constructor ) => IsScriptSafe( constructor )
		&& (IsIncoming( constructor.DeclaringType )
			|| library.GetType( constructor.DeclaringType )?.ShouldExposeMember( constructor ) == true);

	/// <summary>
	/// Identifies shared interface property implementations without exposing their concrete accessors.
	/// Arrays implement generic collection counts through their length and do not provide interface maps.
	/// </summary>
	private static (MethodInfo Getter, MethodInfo Setter) GetInterfacePropertyImplementation( Type type, Type owner, PropertyInfo property )
	{
		if ( type.IsArray )
		{
			if ( property.Name == "Count" && owner.IsConstructedGenericType
				&& (owner.GetGenericTypeDefinition() == typeof( ICollection<> ) || owner.GetGenericTypeDefinition() == typeof( IReadOnlyCollection<> )) )
			{
				return (typeof( Array ).GetProperty( nameof( Array.Length ) ).GetMethod, null);
			}

			return default;
		}

		var map = type.GetInterfaceMap( owner );
		MethodInfo Target( MethodInfo accessor )
		{
			var index = Array.IndexOf( map.InterfaceMethods, accessor );
			return index < 0 ? null : map.TargetMethods[index];
		}

		return (Target( property.GetMethod ), Target( property.SetMethod ));
	}

	/// <summary>
	/// Reads ordinary catalog members or the incoming CLR members awaiting registration.
	/// </summary>
	private IEnumerable<MemberInfo> GetExposedMembers( Type type, Type receiver = null ) => IsIncoming( type )
		? GetIncomingMembers( type )
		: library.GetType( type )?.Members.Select( member => member.MemberInfo ) ?? ScriptFrameworkApi.GetInterfaceMembers( type, receiver );

	/// <summary>
	/// Applies the registered catalog's visibility rules without constructing attributes or registering types.
	/// Inherited engine APIs still require approval from their existing catalog.
	/// </summary>
	private IEnumerable<MemberInfo> GetIncomingMembers( Type type )
	{
		foreach ( var member in type.GetMembers( BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static ) )
		{
			if ( member is not (MethodInfo or PropertyInfo or FieldInfo) ) continue;

			if ( !IsIncoming( member.DeclaringType ) )
			{
				var registered = library.GetType( member.DeclaringType )?.Members.FirstOrDefault( x => x.MemberInfo.HasSameMetadataDefinitionAs( member ) );
				if ( registered is not null )
				{
					// GetType resolves a constructed base to its open definition. That catalog
					// approves the member, but its signature can still contain unbound parameters.
					if ( registered.CanShareDirectly && registered.MemberInfo.DeclaringType == member.DeclaringType )
					{
						yield return registered.MemberInfo;
					}
					else
					{
						yield return registered.HasMemberAttribute ? member : FirstInheritedView( type, member );
					}
				}
				continue;
			}

			if ( member is FieldInfo field && field.IsDefined( typeof( CompilerGeneratedAttribute ), true ) && field.GetEventInfo() is null ) continue;
			if ( member is MethodInfo method )
			{
				if ( method.Name is "Finalize" or "ToString" or "Equals" or "GetHashCode" ) continue;
				if ( method.Name == "GetType" && method.DeclaringType == typeof( object ) ) continue;
				if ( method.IsSpecialName && MethodDescription.ClassifyOperator( method ) == OperatorKind.None ) continue;
			}

			if ( member.DeclaringType != type )
			{
				var declaringMember = member.DeclaringType.GetMemberWithSameMetadataDefinitionAs( member );
				bool shareDirectly = !member.DeclaringType.IsGenericType &&
					declaringMember is not PropertyInfo { GetMethod.IsPrivate: true } and not PropertyInfo { SetMethod.IsPrivate: true };
				if ( !declaringMember.GetCustomAttributes( false ).Any( a => a is IMemberAttribute ) )
				{
					yield return shareDirectly ? declaringMember : FirstInheritedView( type, member );
					continue;
				}
			}

			yield return member;
		}
	}

	/// <summary>
	/// TypeDescription reflects a closed generic base through its first subclass. The same happens
	/// when a private accessor disappears. Further subclasses share that inherited view.
	/// </summary>
	private static MemberInfo FirstInheritedView( Type type, MemberInfo member )
	{
		var first = type;
		while ( first.BaseType is { IsGenericType: false } parent && parent != member.DeclaringType )
		{
			first = parent;
		}

		if ( first == type ) return member;

		return first.GetMember( member.Name, member.MemberType, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance )
			.FirstOrDefault( candidate => candidate.HasSameMetadataDefinitionAs( member ) ) ?? member;
	}

	private static bool HasVirtualSlot( List<MemberInfo> members, MethodInfo slot )
	{
		foreach ( var member in members )
		{
			if ( member is MethodInfo { IsVirtual: true } method && method.GetBaseDefinition() == slot )
			{
				return true;
			}
		}

		return false;
	}

	private static bool IsPublicMember( MemberInfo member ) => member switch
	{
		MethodInfo method => method.IsPublic,
		FieldInfo field => field.IsPublic,
		PropertyInfo property => property.GetMethod?.IsPublic == true || property.SetMethod?.IsPublic == true,
		_ => false
	};

	private static (string Name, bool IsStatic, MemberTypes Kind) MemberKey( MemberInfo member ) =>
		(member.Name, member switch
		{
			MethodInfo method => method.IsStatic,
			FieldInfo field => field.IsStatic,
			PropertyInfo property => (property.GetMethod ?? property.SetMethod)?.IsStatic == true,
			_ => false
		}, member.MemberType);

	static bool IsScriptSafe( MemberInfo member ) => !IsBlockingWait( member ) && ScriptSafety.IsScriptSafe( member );

	// Scripts must await native work instead of blocking the thread that completes it.
	static bool IsBlockingWait( MemberInfo member ) => member is MethodInfo method
		&& method.DeclaringType == typeof( TaskSource )
		&& method.Name is nameof( TaskSource.WaitAll ) or nameof( TaskSource.WaitAny );

	// A catalog type carrying a hard-blocked name must not reach a script, whichever assembly declared it
	internal static bool IsHardBlocked( Type type ) => type?.FullName is { } name && AccessRules.Instance.IsBlocked( name );

	// Compiled game code can't use these, so neither can a script, whichever catalog approved them
	internal static bool IsDenied( MemberInfo member ) => member.DeclaringType?.Assembly.IsDynamic == false && AccessRules.Instance.IsDenied( member );

	// The base classes compiled game code may have. Breen has no per-slot override approval, so a class with
	// a slot compiled code may not override, in a signature a script can declare, isn't derivable at all
	internal static bool IsDerivable( Type type ) => AccessRules.IsDerivable( type ) && !type
		.GetMethods( BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance )
		.Any( method => method.IsVirtual && !method.IsFinal && (method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly)
			&& ScriptSafety.IsScriptSafe( method ) && AccessRules.IsNoOverride( method ) );
}
