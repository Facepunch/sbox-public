using Sandbox.Engine;
using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Sandbox;

/// <summary>
/// We cache results for some expensive reflection queries.
/// This results in large performance improvements during various operations (Cloning, NetworkSpawn, Serialization...)
/// </summary>
internal static class ReflectionQueryCache
{
	private static Dictionary<Type, bool> _isTypeCloneableByCopy = new();
	private static Dictionary<Type, bool> _isICloneableSafe = new();
	private static Dictionary<Type, bool> _isResourceType = new();
	private static Dictionary<Type, MemberDescription[]> _orderedMemberCache = new();

	// Holds compiled delegates, which hotload can't upgrade; cleared explicitly in ClearTypeCache instead.
	[SkipHotload]
	private static Dictionary<Type, MemberCloner[]> _clonePlanCache = new();
	private static Dictionary<Type, PropertyDescription[]> _requiredComponentMemberCache = new();

	public record SyncVarPropertyAndAttribute( PropertyInfo Property, SyncAttribute Attribute )
	{
		/// <summary>
		/// Hash of the declaring type and property name, used to build network slots.
		/// </summary>
		public int NameHash { get; init; }

		public string DebugName { get; init; }
	}
	private static Dictionary<Type, SyncVarPropertyAndAttribute[]> _syncVarMemberCache = new();

	internal static bool IsEmpty => _isTypeCloneableByCopy.Count == 0
		&& _isICloneableSafe.Count == 0
		&& _isResourceType.Count == 0
		&& _orderedMemberCache.Count == 0
		&& _requiredComponentMemberCache.Count == 0
		&& _syncVarMemberCache.Count == 0
		&& _clonePlanCache.Count == 0;

	/// <summary>
	/// Clears the type cache, called after HotLoad and after a game ended.
	/// Called from <see cref="Sandbox.Engine.GlobalContext.OnHotload"/> and <see cref="Game.Close"/>.
	/// </summary>
	public static void ClearTypeCache()
	{
		_isTypeCloneableByCopy.Clear();
		_isICloneableSafe.Clear();
		_isResourceType.Clear();
		_orderedMemberCache.Clear();
		_requiredComponentMemberCache.Clear();
		_syncVarMemberCache.Clear();
		_clonePlanCache.Clear();
	}

	/// <summary>
	/// Returns true if this type's ICloneable.Clone() is safe to call during cloning,
	/// meaning the type declares its own Clone() rather than inheriting a shallow-copy
	/// implementation from a BCL base type (Delegate, Array, etc.).
	/// Result is cached since GetMethod is expensive.
	/// </summary>
	public static bool IsICloneableSafe( Type t )
	{
		if ( _isICloneableSafe.TryGetValue( t, out var cached ) )
			return cached;

		bool isSafe = false;

		if ( typeof( ICloneable ).IsAssignableFrom( t ) )
		{
			// Resolve via the interface map so explicit/non-public Clone() implementations are caught too
			var map = t.GetInterfaceMap( typeof( ICloneable ) );
			var target = map.TargetMethods.Length > 0 ? map.TargetMethods[0] : null;
			isSafe = target is not null && target.DeclaringType == t;
		}

		_isICloneableSafe[t] = isSafe;
		return isSafe;
	}

	/// <summary>
	/// Returns true if the given type is a Resource subtype. Cached per type.
	/// </summary>
	public static bool IsResourceType( Type t )
	{
		if ( _isResourceType.TryGetValue( t, out var cached ) )
			return cached;

		var result = t.IsAssignableTo( typeof( Resource ) );
		_isResourceType[t] = result;
		return result;
	}

	/// <summary>
	/// Returns true if the value is an inline embedded resource (no disk path and holds generator data).
	/// Uses <see cref="IsResourceType"/> as a cached type-level gate to skip the instance check for non-Resource types.
	/// </summary>
	public static bool IsInlineEmbeddedResource( object value, Type valueType )
	{
		if ( !IsResourceType( valueType ) )
			return false;

		return value is Resource { ResourcePath: null or "", EmbeddedResource: not null };
	}

	/// <summary>
	/// Returns all properties and fields that should be (de)serialized to JSON, keyed by name.
	/// Also sorts the members for historic reasons.
	/// </summary>
	public static MemberDescription[] OrderedSerializableMembers( Type t )
	{
		if ( _orderedMemberCache.TryGetValue( t, out var members ) )
		{
			return members;
		}

		// A member hidden with `new` shows up alongside the member hiding it, under the same name.
		// JSON is keyed by name, so keep only the most derived one, same as C# lookup does.
		var all = AllOrderedSerializableMembers( t );
		if ( all is null )
			return Array.Empty<MemberDescription>();

		var fieldAndPropertyMembers = all
			.GroupBy( x => x.Name, StringComparer.Ordinal )
			.Select( g => g.MinBy( x => InheritanceDepth( t, x.MemberInfo?.DeclaringType ) ) )
			.OrderBy( x => x.Name ).ToArray();
		_orderedMemberCache[t] = fieldAndPropertyMembers;

		return fieldAndPropertyMembers;
	}

	/// <summary>
	/// Every serializable property and field, including ones hidden by a derived member with the same name.
	/// Null if the type isn't in the TypeLibrary.
	/// </summary>
	private static MemberDescription[] AllOrderedSerializableMembers( Type t )
	{
		var type = GlobalContext.Current.TypeLibrary.GetType( t );

		if ( type is null )
		{
			Log.Warning( $"TypeLibrary could not find {t}" );
			return null;
		}

		// It's fucked that we need to order the members for cloning, but some games actually rely on that order.
		// See https://github.com/Facepunch/sbox/issues/1785
		return type.Members.Where( ShouldSerializeMember ).OrderBy( x => x.Name ).ToArray();
	}

	/// <summary>
	/// One <see cref="MemberCloner"/> per serializable member, ordered by name.
	/// Unlike <see cref="OrderedSerializableMembers"/>, hidden members are kept so their values are cloned too.
	/// </summary>
	public static MemberCloner[] ClonePlan( Type t )
	{
		if ( _clonePlanCache.TryGetValue( t, out var plan ) )
		{
			return plan;
		}

		var members = AllOrderedSerializableMembers( t ) ?? Array.Empty<MemberDescription>();
		plan = new MemberCloner[members.Length];
		for ( int i = 0; i < members.Length; i++ )
		{
			plan[i] = new MemberCloner( members[i] );
		}

		_clonePlanCache[t] = plan;
		return plan;
	}

	private static bool ShouldSerializeMember( MemberDescription memberDesc )
	{
		if ( memberDesc is not PropertyDescription && memberDesc is not FieldDescription ) return false;
		if ( memberDesc.IsStatic ) return false;

		return memberDesc.HasAttribute<PropertyAttribute>() && !memberDesc.HasAttribute<JsonIgnoreAttribute>();
	}

	/// <summary>
	/// How many base types up from <paramref name="t"/> <paramref name="declaringType"/> is. 0 is <paramref name="t"/> itself.
	/// </summary>
	private static int InheritanceDepth( Type t, Type declaringType )
	{
		if ( declaringType is null )
			return int.MaxValue;

		var depth = 0;
		for ( var bt = t; bt is not null; bt = bt.BaseType, depth++ )
		{
			if ( bt == declaringType )
				return depth;

			if ( bt.IsGenericType && declaringType.IsGenericTypeDefinition && bt.GetGenericTypeDefinition() == declaringType )
				return depth;
		}

		return int.MaxValue;
	}

	/// <summary>
	/// Returns all properties that have a [RequireComponent] attribute.
	/// </summary>
	public static PropertyDescription[] RequiredComponentMembers( Type t )
	{
		if ( _requiredComponentMemberCache.TryGetValue( t, out var members ) )
		{
			return members;
		}

		var type = GlobalContext.Current.TypeLibrary.GetType( t );

		if ( type is null )
		{
			Log.Warning( $"TypeLibrary could not find {t}" );
			return Array.Empty<PropertyDescription>();
		}

		var requiredComponentProps = type.Properties
			.Where( IsRequiredComponent )
			.ToArray();

		_requiredComponentMemberCache[t] = requiredComponentProps;

		return requiredComponentProps;
	}

	private static bool IsRequiredComponent( PropertyDescription prop )
	{
		return prop.HasAttribute<RequireComponentAttribute>();
	}

	/// <summary>
	/// Returns all properties that have a [Sync] attribute.
	/// </summary>
	public static SyncVarPropertyAndAttribute[] SyncProperties( Type t )
	{
		if ( _syncVarMemberCache.TryGetValue( t, out var members ) )
		{
			return members;
		}

		return BuildSyncProperties( t );
	}

	/// <summary>
	/// The id codegen gives a [Sync] property, which only knows a generic type by its definition.
	/// </summary>
	internal static int GetSyncIdentity( PropertyInfo property )
	{
		var type = property.DeclaringType;
		if ( type.IsGenericType )
			type = type.GetGenericTypeDefinition();

		return $"{type.FullName}.{property.Name}".FastHash();
	}

	private static SyncVarPropertyAndAttribute[] BuildSyncProperties( Type t )
	{
		var properties = new List<PropertyInfo>();
		var currentType = t;

		// Collect all properties from the type and its base types
		while ( currentType != null )
		{
			var ourProperties = currentType.GetProperties( BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly );
			properties.AddRange( ourProperties );
			currentType = currentType.BaseType;
		}

		// Find properties with the [Sync] attribute and create records
		var syncProperties = properties
			.Select( prop =>
			{
				var syncAttribute = prop.GetCustomAttributes( typeof( SyncAttribute ), inherit: true ).FirstOrDefault() as SyncAttribute;
				if ( syncAttribute != null )
				{
					var originType = prop.DeclaringType ?? t;

					return new SyncVarPropertyAndAttribute( prop, syncAttribute )
					{
						NameHash = GetSyncIdentity( prop ),
						DebugName = $"{originType.Name}.{prop.Name}"
					};
				}
				return null;
			} )
			.Where( x => x != null )
			.ToArray();

		_syncVarMemberCache[t] = syncProperties;

		return syncProperties;
	}

	/// <summary>
	/// Determines if a type can be cloned by a simple copy.
	/// This recursively walks through all properties and fields of the type to determine if they are cloneable by copy.
	/// Since this is fairly expensive, we cache the results for each type.
	/// </summary>
	public static bool IsTypeCloneableByCopy( Type t )
	{
		if ( _isTypeCloneableByCopy.TryGetValue( t, out var result ) )
		{
			return result;
		}

		// Use a HashSet to track types being processed to avoid infinite recursion
		_processingTypesCache.Clear();
		var isCloneableByCopy = IsTypeCloneableByCopyInternal( t, _processingTypesCache );

		_isTypeCloneableByCopy[t] = isCloneableByCopy;

		return isCloneableByCopy;
	}

	// Avoid allocation -> cache this
	private static HashSet<Type> _processingTypesCache = new();

	private static bool IsTypeCloneableByCopyInternal( Type t, HashSet<Type> processingTypes )
	{
		if ( t.IsPrimitive || t.IsEnum || t == typeof( string ) )
		{
			return true;
		}

		// Resource references can just be copied, embedded resoures are handled further during cloning
		if ( t.HasBaseType( "Sandbox.Resource" ) )
		{
			return true;
		}

		// Immutable lists are safe to copy, if their containing type is safe to copy
		if ( IsImmutableType( t ) )
		{
			return IsTypeCloneableByCopyInternal( t.GetGenericArguments()[0], processingTypes );
		}

		// Other Ref types are not cloneable by copy
		if ( !t.IsValueType )
		{
			return false;
		}

		if ( processingTypes.Contains( t ) )
		{
			// If the type is already being processed, return to avoid infinite recursion
			return true;
		}

		processingTypes.Add( t );

		// For value types check if all properties are cloneable by copy
		foreach ( var prop in t.GetProperties() )
		{
			if ( ShouldSkipPropertyTypeCheck( prop ) )
			{
				continue;
			}

			var isCloneable = IsTypeCloneableByCopyInternal( prop.PropertyType, processingTypes );
			_isTypeCloneableByCopy[prop.PropertyType] = isCloneable;
			if ( !isCloneable )
			{
				processingTypes.Remove( t );
				return false;
			}
		}

		foreach ( var field in t.GetFields() )
		{
			if ( ShouldSkipFieldTypeCheck( field ) )
			{
				continue;
			}

			var isCloneable = IsTypeCloneableByCopyInternal( field.FieldType, processingTypes );
			_isTypeCloneableByCopy[field.FieldType] = isCloneable;
			if ( !isCloneable )
			{
				processingTypes.Remove( t );
				return false;
			}
		}

		processingTypes.Remove( t );
		return true;
	}

	private static bool ShouldSkipPropertyTypeCheck( PropertyInfo prop )
	{
		var alwaysCheck = prop.HasAttribute( typeof( JsonIncludeAttribute ) ) || prop.HasAttribute( typeof( PropertyAttribute ) );
		var ignoredByDefault = prop.HasAttribute( typeof( JsonIgnoreAttribute ) ) || !prop.CanWrite || prop.SetMethod is null || prop.SetMethod.IsPrivate || prop.SetMethod.IsVirtual || (prop.GetMethod is not null && (prop.GetMethod.IsStatic || prop.GetMethod.IsVirtual));
		return !alwaysCheck && ignoredByDefault;
	}

	private static bool ShouldSkipFieldTypeCheck( FieldInfo field )
	{
		var alwaysCheck = field.HasAttribute( typeof( JsonIncludeAttribute ) ) || field.HasAttribute( typeof( PropertyAttribute ) );
		var ignoredByDefault = field.HasAttribute( typeof( JsonIgnoreAttribute ) ) || field.IsPrivate || field.IsStatic;
		return !alwaysCheck && ignoredByDefault;
	}

	private static bool IsImmutableType( Type t )
	{
		if ( !t.IsGenericType ) return false;

		return t.GetGenericTypeDefinition() == typeof( ImmutableList<> ) || t.GetGenericTypeDefinition() == typeof( ImmutableArray<> );
	}
}
