using Facepunch.ActionGraphs;
using Sandbox.UI;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;

namespace Sandbox.Internal;

/// <summary>
/// Provides discovery, construction and member access for registered types.
/// </summary>
[Expose, SkipHotload]
public partial class TypeLibrary
{
	/// <summary>
	/// The editor's TypeLibrary contains the game's typelibrary as well as all the editor types. 
	/// This is null when not running in editor mode!
	/// </summary>
	internal static TypeLibrary Editor;

	/// <summary>
	/// The current TypeLibrary. God we could make TypeLibrary a big sexy static class how awesome would that be.
	/// </summary>
	//internal static TypeLibrary Current;

	Logger log;

	static readonly System.Threading.Tasks.ParallelOptions AddTypeParallelOptions = new()
	{
		MaxDegreeOfParallelism = Math.Clamp( Environment.ProcessorCount, 1, 16 )
	};

	/// <summary>
	/// A list of loaded types.
	/// </summary>
	internal HashSet<Type> Types;
	internal Dictionary<int, WeakReference<TypeDescription>> removedTypes = new();

	readonly ConcurrentDictionary<Type, TypeDescription> typedata;
	readonly ConcurrentDictionary<int, MemberDescription> members;

	internal ConcurrentQueue<Action> PostAddCallbacks;

	readonly Type onDemandBaseType;
	readonly object onDemandLock = new();

	internal TypeLibrary( Type onDemandBaseType = null )
	{
		this.onDemandBaseType = onDemandBaseType;
		log = new Logger( $"TypeLibrary" );
		log.Trace( "Created" );

		int concurrencyLevel = Environment.ProcessorCount;
		Types = new HashSet<Type>( 512 );
		typedata = new ConcurrentDictionary<Type, TypeDescription>( concurrencyLevel, onDemandBaseType is null ? 2048 : 128 );
		members = new ConcurrentDictionary<int, MemberDescription>( concurrencyLevel, onDemandBaseType is null ? 65536 : 1024 );
	}

	/// <summary>Compiled panel apps register controls as they construct them, without scanning the engine's assemblies.</summary>
	internal void RegisterOnDemand( Type type )
	{
		if ( onDemandBaseType is null || !type.IsAssignableTo( onDemandBaseType ) || typedata.ContainsKey( type ) ) return;
		lock ( onDemandLock )
		{
			var missing = new List<Type>();
			for ( var current = type; current is not null && current.IsAssignableTo( onDemandBaseType ); current = current.BaseType )
			{
				if ( !typedata.ContainsKey( current ) ) missing.Add( current );
			}
			// These are the host's compiled controls, including internal ones. Their bases are added first by AddTypes.
			if ( missing.Count > 0 ) AddTypes( missing, true );
		}
	}

	/// <summary>
	/// Clean up after ourselves
	/// </summary>
	internal void Dispose()
	{
		log.Trace( "Dispose" );

		foreach ( var description in typedata.Values )
		{
			description.Dispose();
		}

		Types.Clear();
		typedata.Clear();
		members.Clear();
		removedTypes.Clear();
		InvalidateCache();
		ResetBytePack();
		PostAddCallbacks = null;
	}

	/// <summary>
	/// Add essential types from <c>System</c> assemblies, for example
	/// <see cref="object"/>, <see cref="string"/>, <see cref="int"/>, and <see cref="Enumerable"/>.
	/// Only public members of these types will be added.
	/// </summary>
	internal void AddIntrinsicTypes()
	{
		var coreLibAsm = typeof( object ).Assembly;

		foreach ( var type in IntrinsicTypes )
		{
			if ( (type.Assembly == coreLibAsm || type.Assembly == typeof( Enumerable ).Assembly
				|| type.Assembly == typeof( System.Text.Json.Nodes.JsonNode ).Assembly) && Types.Add( type ) )
			{
				AddType( type, false );
			}
		}

		InvalidateCache();
		ResetBytePack();
	}

	/// <summary>
	/// Add an assembly yo the library.
	/// If marked as dynamic then all types are added.
	/// </summary>
	internal void AddAssembly( Assembly incoming, bool isDynamic )
	{
		if ( incoming == null ) throw new System.ArgumentNullException( nameof( incoming ) );

		log.Trace( $"Registering {incoming} (dynamic:{isDynamic})" );
		// Engine facades keep forwarding public APIs as their implementation moves into lower tiers.
		// Forwarded types are still builtin types, never dynamic addon definitions.
		var types = incoming.GetTypes().AsEnumerable();
		if ( !isDynamic ) types = types.Concat( incoming.GetForwardedTypes().Where( type => !typedata.ContainsKey( type ) ) );
		AddTypes( types, isDynamic );
	}

	/// <summary>
	/// Add types to the library. For an assembly that gains types after it was added, such as the script
	/// assembly when more scripts load, pass only the new ones: the types already here are left as they are.
	/// </summary>
	internal void AddTypes( IEnumerable<Type> incoming, bool isDynamic )
	{
		var types = incoming
						.Where( x => !x.IsAssignableTo( typeof( Delegate ) ) )
						.Where( x => isDynamic || ShouldExposeType( x ) )
						.ToArray();

		if ( types.Length == 0 )
			return;

		// Waiting for parallel reflection can pump the game queue and start another mount
		// inside this registration. Publish the entire batch before running any callbacks.
		var callbacks = new ConcurrentQueue<Action>();
		using ( Sandbox.Tasks.SyncContext.Scope( null ) )
		{
			var previous = PostAddCallbacks;
			PostAddCallbacks = callbacks;
			try { RegisterBatch( types, isDynamic ); }
			finally { PostAddCallbacks = previous; }
		}

		while ( callbacks.TryDequeue( out var callback ) )
			callback();
	}

	void RegisterBatch( Type[] types, bool isDynamic )
	{
		try
		{
			// Bases first, so derived types can share the descriptions of the members they inherit
			var waves = new List<List<Type>>( 8 );
			foreach ( var t in types )
			{
				var depth = InheritanceDepth( t );
				while ( waves.Count <= depth )
				{
					waves.Add( null );
				}

				(waves[depth] ??= new List<Type>()).Add( t );
			}

			// Siblings walk the same base chain to inherit display attributes. Only share this
			// reflection work inside the batch, so a hotload always sees the new attributes.
			var baseDisplays = new ConcurrentDictionary<Type, DisplayInfo>();
			for ( int i = 0; i < waves.Count; i++ )
			{
				var wave = waves[i];
				if ( wave is null ) continue;

				if ( wave.Count < 8 )
				{
					for ( int j = 0; j < wave.Count; j++ )
					{
						AddType( wave[j], isDynamic, baseDisplays );
					}
				}
				else
				{
					System.Threading.Tasks.Parallel.ForEach( wave, AddTypeParallelOptions, t => AddType( t, isDynamic, baseDisplays ) );
				}
			}
		}
		finally
		{
			// If one type throws, the others are already live - track them so RemoveAssembly takes
			// them out again, otherwise they outlive hotloads next to the incoming versions
			Types.EnsureCapacity( Types.Count + types.Length );
			foreach ( var t in types )
			{
				if ( typedata.ContainsKey( t ) )
					Types.Add( t );
			}

			InvalidateCache();
			ResetBytePack();
		}
	}

	// These types get sucked in the library
	// we do this manaully so we don't accidentally
	// allow access to something that shouldn't be accessed.
	//
	// All public members of these types must be safe to use.
	private static HashSet<Type> IntrinsicTypes { get; } = new()
	{
		// System
		typeof(object),
		typeof(Math), typeof(MathF),
		typeof(Random),
		typeof(Guid),
		typeof(DateTime), typeof(DateTimeKind),
		typeof(char), typeof(string),
		// The runtime keeps it memory-safe when calls race; only the members in WhitelistedSystemMembers
		typeof(System.Text.StringBuilder),
		typeof(bool),
		typeof(byte), typeof(sbyte),
		typeof(ushort), typeof(short),
		typeof(uint), typeof(int),
		typeof(ulong), typeof(long),
		typeof(float), typeof(double),
		typeof(Nullable<>),
		typeof(List<>),
		typeof(Dictionary<,>),
		typeof(HashSet<>),
		typeof(Array),
		typeof(IList<>),
		typeof(ICollection<>),
		typeof(IReadOnlyCollection<>),
		typeof(IReadOnlyList<>),
		typeof(System.Collections.IEnumerable),
		typeof(IEnumerable<>),
		typeof(Enumerable),
		typeof(System.Collections.IEnumerator),
		typeof(IEnumerator<>),
		typeof(IDisposable),
		typeof(System.Threading.Tasks.Task),
		typeof(System.Threading.Tasks.Task<>),
		typeof(System.Threading.CancellationToken),
		typeof(System.Threading.CancellationTokenSource),
		typeof(Exception),
		typeof(AggregateException),
		typeof(System.Text.Json.Nodes.JsonNode),
		typeof(System.Text.Json.Nodes.JsonObject),
		typeof(System.Text.Json.Nodes.JsonArray),
		typeof(System.Text.Json.Nodes.JsonValue),
		typeof(ValueTuple<>),
		typeof(ValueTuple<,>),
		typeof(ValueTuple<,,>),
		typeof(ValueTuple<,,,>),
		typeof(ValueTuple<,,,,>),
		typeof(ValueTuple<,,,,,>),
		typeof(ValueTuple<,,,,,,>),
		typeof(ValueTuple<,,,,,,,>),

		// Sandbox
		typeof(Sandbox.SandboxSystemExtensions),
		typeof(MathX),
		typeof(StringToken),
		typeof(BaseFileSystem),
		typeof(Logger),
		typeof(PropertyAttribute),
		typeof(DefaultValueAttribute),
		typeof(RequireComponentAttribute),
		typeof(ButtonAttribute),
		typeof(ClientEditableAttribute),
		typeof(TagAttribute),
		typeof(AliasAttribute),
		typeof(SpawnableAttribute),
		typeof(SelectionBaseAttribute),
		typeof(AssetHintAttribute),
		typeof(PlaceholderAttribute),
		typeof(AdvancedAttribute),
		typeof(InlineEditorAttribute),
		typeof(KeyPropertyAttribute),
		typeof(ToggleGroupAttribute),
		typeof(EnumButtonGroupAttribute),
		typeof(EnumDropdownAttribute),
		typeof(MinMaxSliderAttribute),
		typeof(SliderGradientAttribute),
		typeof(TimeRangeAttribute),
		typeof(ValueRangeAttribute),
		typeof(ChangeAttribute),
		typeof(ConVarAttribute),
		typeof(ConCmdAttribute),
		typeof(ConVarFlags),
		typeof(ClassNameAttribute),
		typeof(TitleAttribute),
		typeof(DescriptionAttribute),
		typeof(IconAttribute),
		typeof(CategoryAttribute),
		typeof(GroupAttribute),
		typeof(OrderAttribute),
		typeof(HeaderAttribute),
		typeof(SpaceAttribute),
		typeof(HideAttribute),
		typeof(ReadOnlyAttribute),
		typeof(TextAreaAttribute),
		typeof(InputActionAttribute),
		typeof(RangeAttribute),
		typeof(StepAttribute),
		typeof(MinMaxAttribute),
		typeof(RealTime),
		typeof(Rect),
		typeof(RectInt),
		typeof(Rect3D),
		typeof(Vector2),
		typeof(Vector3),
		typeof(Vector4),
		typeof(Vector2Int),
		typeof(Vector3Int),
		typeof(Color),
		typeof(Color.Rgba16),
		typeof(Color32),
		typeof(ColorHsv),
		typeof(Gradient),
		typeof(Capsule),
		typeof(Line),
		typeof(Ray),
		typeof(Transform),
		typeof(BBox),
		typeof(Sphere),
		typeof(Frustum),
		typeof(Plane),
		typeof(Matrix),
		typeof(Length),
		typeof(Angles),
		typeof(Rotation),
		typeof(Margin),
		typeof(RealTimeSince),
		typeof(RealTimeUntil),
		typeof(Curve),
		typeof(CurveRange),
		typeof(RangedFloat),
		typeof(TextFlag),

		// UI
		typeof(Sandbox.UI.StyleSheetAttribute),
		typeof(Sandbox.UI.OverflowMode),
		typeof(Sandbox.UI.Align),
		typeof(Sandbox.UI.PositionMode),
		typeof(Sandbox.UI.FlexDirection),
		typeof(Sandbox.UI.Justify),
		typeof(Sandbox.UI.DisplayMode),
		typeof(Sandbox.UI.GridAutoFlow),
		typeof(Sandbox.UI.PointerEvents),
		typeof(Sandbox.UI.Wrap),
		typeof(Sandbox.UI.TextAlign),
		typeof(Sandbox.UI.TextOverflow),
		typeof(Sandbox.UI.WordBreak),
		typeof(Sandbox.UI.TextTransform),
		typeof(Sandbox.UI.TextSkipInk),
		typeof(Sandbox.UI.TextDecorationStyle),
		typeof(Sandbox.UI.TextDecoration),
		typeof(Sandbox.UI.WhiteSpace),
		typeof(Sandbox.UI.FontStyle),
		typeof(Sandbox.UI.FontVariationSettings),
		typeof(Sandbox.UI.FontOpticalSizing),
		typeof(Sandbox.UI.ImageRendering),
		typeof(Sandbox.UI.BorderImageFill),
		typeof(Sandbox.UI.BorderImageRepeat),
		typeof(Sandbox.UI.BackgroundRepeat),
		typeof(Sandbox.UI.MaskMode),
		typeof(Sandbox.UI.MaskScope),
		typeof(Sandbox.UI.FontSmooth),
		typeof(Sandbox.UI.ObjectFit),
		typeof(Sandbox.UI.ObjectFit),

		// ActionGraph
		typeof(AssignmentKind)
	};

	/// <summary>
	/// For some system types we only want to expose a subset of public members, including constructors.
	/// ConstructorInfo.ConstructorName explicitly permits public constructors for these types. In the future
	/// we should try to use the same whitelist as when checking user code, but that's a bit scary.
	/// </summary>
	private static Dictionary<Type, HashSet<string>> WhitelistedSystemMembers { get; } = new()
	{
		{ typeof(Array), new() { nameof(Array.Length) } },
		{ typeof(IList<>), new() { nameof(IList<object>.Count) } },
		// Observe host-owned async work without exposing scheduling or reflection APIs.
		{ typeof(System.Threading.Tasks.Task), new() { "IsCompleted", "IsCompletedSuccessfully", "IsCanceled", "IsFaulted", "Exception" } },
		{ typeof(System.Threading.Tasks.Task<>), new() },
		{ typeof(System.Threading.CancellationToken), new() { ConstructorInfo.ConstructorName, "None", "IsCancellationRequested", "CanBeCanceled", "ThrowIfCancellationRequested" } },
		{ typeof(System.Threading.CancellationTokenSource), new() { ConstructorInfo.ConstructorName, "Token", "Cancel", "Dispose", "IsCancellationRequested" } },
		// Building and reading text. Chunk enumeration, runes and moving chunks to another builder stay out
		{ typeof(System.Text.StringBuilder), new() { ConstructorInfo.ConstructorName, "Length", "Capacity", "MaxCapacity", "Chars", "EnsureCapacity",
			"ToString", "CopyTo", "Clear", "Remove", "Append", "AppendLine", "AppendFormat", "AppendJoin", "Insert", "Replace" } },
		{ typeof(Exception), new() { ConstructorInfo.ConstructorName, "Message", "InnerException", "GetBaseException" } },
		{ typeof(AggregateException), new() { ConstructorInfo.ConstructorName, "Message", "InnerExceptions", "GetBaseException" } }
	};

	internal static bool IsIntrinsicType( Type t )
	{
		return IntrinsicTypes.Contains( t );
	}

	static bool ShouldExposeType( Type t )
	{
		if ( System.Attribute.IsDefined( t, typeof( LibraryAttribute ) ) ) return true;
		if ( System.Attribute.IsDefined( t, typeof( ExposeAttribute ) ) ) return true;
		if ( System.Attribute.IsDefined( t, typeof( ActionGraphIncludeAttribute ) ) ) return true;

		if ( IsIntrinsicType( t ) ) return true;

		// Only public nested types inherit exposure. Nonpublic types need an explicit opt-in above.
		if ( t.IsNestedPublic )
		{
			if ( System.Attribute.IsDefined( t, typeof( System.Runtime.CompilerServices.CompilerGeneratedAttribute ) ) )
				return false;

			return ShouldExposeType( t.DeclaringType );
		}

		return false;
	}

	/// <summary>
	/// Checks intrinsic member approval against the declaring type's generic definition.
	/// </summary>
	internal static bool ShouldExposePublicSystemMember( MemberInfo member )
	{
		var type = member.DeclaringType;
		if ( type is null )
		{
			return false;
		}

		if ( type.IsConstructedGenericType )
		{
			type = type.GetGenericTypeDefinition();
		}

		if ( !IntrinsicTypes.Contains( type ) )
		{
			return false;
		}

		if ( !WhitelistedSystemMembers.TryGetValue( type, out var whitelisted ) )
		{
			// If not specifically whitelisted, allow all public members

			return true;
		}

		return whitelisted.Contains( member.Name );
	}

	static int InheritanceDepth( Type type )
	{
		var depth = 0;
		for ( var t = type.BaseType; t is not null; t = t.BaseType ) depth++;
		return depth;
	}

	private void AddType( Type type, bool dynamicAssembly, ConcurrentDictionary<Type, DisplayInfo> baseDisplays = null )
	{
		TypeDescription previous = TakeRemovedType( type );

		var typeData = TypeDescription.Create( this, type, dynamicAssembly, previous, baseDisplays );

		typedata[type] = typeData;

		foreach ( var m in typeData.Members )
		{
			if ( ReferenceEquals( m.TypeDescription, typeData ) )
			{
				members[m.Identity] = m;
			}
		}
	}

	/// <summary>
	/// Find a type that was previously removed
	/// </summary>
	private TypeDescription TakeRemovedType( Type type )
	{
		var ident = TypeDescription.GetTypeIdentity( type );

		WeakReference<TypeDescription> reference = default;

		lock ( removedTypes )
		{
			if ( !removedTypes.TryGetValue( ident, out reference ) )
				return null;

			removedTypes.Remove( ident );
		}

		if ( !reference.TryGetTarget( out var targetType ) )
			return null;

		return targetType;

	}

	/// <summary>
	/// Store this type in the removed list, incase the assembly comes back. We
	/// can re-initialize it - so all the references to it will be unchanged.
	/// </summary>
	private void StoreRemovedType( TypeDescription td )
	{
		removedTypes[td.Identity] = new WeakReference<TypeDescription>( td );
	}

	/// <summary>
	/// Removed all of the stored removed types
	/// </summary>
	internal void ClearRemovedTypes()
	{
		removedTypes.Clear();
	}

	/// <summary>
	/// Remove a specific assembly and all types associated with it
	/// </summary>
	internal void RemoveAssembly( Assembly asm )
	{
		ResetBytePack();

		log.Trace( $"Removing {asm}" );

		var outgoing = typedata.Where( x => x.Key.Assembly == asm ).Select( x => x.Key )
			.Union( Types.Where( x => x.Assembly == asm ) )
			.ToArray();

		foreach ( var type in outgoing )
		{
			Types.Remove( type );
			log.Trace( $" - {type}" );

			if ( typedata.TryRemove( type, out var typeDescription ) )
			{
				foreach ( var m in typeDescription.Members )
				{
					if ( ReferenceEquals( m.TypeDescription, typeDescription ) )
					{
						members.TryRemove( m.Identity, out _ );
					}
				}

				StoreRemovedType( typeDescription );
				typeDescription?.Dispose( reinitialiseLater: true );
			}
		}

		InvalidateCache();
	}

	/// <summary>
	/// Get hash of a type.
	/// </summary>
	public int GetTypeIdent( Type type )
	{
		var name = TypeDescription.GetIdentityAssemblyAlias( type.Assembly ) ?? type.Assembly.GetName().Name;
		return $"{name}.{type.Name}".FastHash();
	}

	/// <summary>
	/// Get the description for a specific type. This will return null if you don't have whitelist access to the type.
	/// For constructed generic types, this will give you the description of the generic type definition.
	/// </summary>
	public TypeDescription GetType( Type type ) => typedata.GetValueOrDefault( type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : type );

	/// <summary>
	/// Convert a list of <see cref="Type"/> to a list of integers representing their TypeLibrary identity.
	/// </summary>
	internal int[] ToIdentities( Type[] types )
	{
		return types?.Select( t => GetType( t ).Identity ).ToArray();
	}

	/// <summary>
	/// Convert a list of integers representing their TypeLibrary identity to a list of <see cref="Type"/>
	/// </summary>
	internal Type[] FromIdentities( int[] identities )
	{
		return identities?.Select( i => GetTypeByIdent( i ).TargetType ).ToArray();
	}

	/// <summary>
	/// Get a list of types that implement this generic type
	/// </summary>
	public IReadOnlyList<TypeDescription> GetGenericTypes( Type type, Type[] types )
	{
		var genericType = type.MakeGenericType( types );
		return GetTypes( genericType );
	}

	/// <summary>
	/// Get descriptions for all types that derive from T
	/// </summary>
	public IReadOnlyList<TypeDescription> GetTypes( Type type )
	{
		if ( type == null )
			return Cached( HashCode.Combine( "GetTypes", type ), this, static lib => lib.typedata.Values.ToImmutableList() );

		return Cached( HashCode.Combine( "GetTypes", type ), (Library: this, Type: type), static s => s.Library.typedata.Values.Where( x => x.TargetType.IsAssignableTo( s.Type ) ).ToImmutableList() );
	}

	/// <summary>
	/// Find a TypeDescription that derives from <typeparamref name="T"/>, by name
	/// </summary>
	public TypeDescription GetType<T>( string name ) => GetType( typeof( T ), name, false, false );

	/// <summary>
	/// Find a TypeDescription that derives from T by name, which can be an Alias etc.
	/// If preferAddonAssembly is true, then if there are conflicts we'll prefer types that are 
	/// in addon code.
	/// </summary>
	public TypeDescription GetType<T>( string name, bool preferAddonAssembly ) => GetType( typeof( T ), name, preferAddonAssembly, false );

	/// <summary>
	/// Find a TypeDescription that derives from T by name, which can be an Alias etc.
	/// If preferAddonAssembly is true, then if there are conflicts we'll prefer types that are 
	/// in addon code.
	/// If exactFullName is true, the name must match the FullName of the type.
	/// </summary>
	public TypeDescription GetType<T>( string name, bool preferAddonAssembly, bool exactFullName ) => GetType( typeof( T ), name, preferAddonAssembly, exactFullName );

	/// <summary>
	/// Find a TypeDescription that derives from T by name, which can be an Alias etc.
	/// If preferAddonAssembly is true, then if there are conflicts we'll prefer types that are 
	/// in addon code.
	/// </summary>
	/// <param name="type">The base type to search for, or null to search all types</param>
	/// <param name="name">The name to search for, which can be an alias or the full name depending on the value of <paramref name="exactFullName"/></param>
	/// <param name="preferAddonAssembly">If true, then if there are conflicts we'll prefer types that are in addon code.</param>
	/// <param name="exactFullName">If true, the name must match the FullName (or alias) of the type</param>
	public TypeDescription GetType( Type type, string name, bool preferAddonAssembly = false, bool exactFullName = false )
	{
		return Cached( HashCode.Combine( "GetType", type, name, preferAddonAssembly, exactFullName ), (Library: this, Type: type, Name: name, PreferAddonAssembly: preferAddonAssembly, ExactFullName: exactFullName),
			static s => s.Library.GetTypes( s.Type ).Where( x => x.IsNamed( s.Name, s.ExactFullName ) ).OrderBy( x => (x.IsDynamicAssembly == s.PreferAddonAssembly) ? 0 : 1 ).FirstOrDefault() );

	}

	/// <summary>
	/// Get descriptions for all types that derive from T
	/// </summary>
	public IReadOnlyList<TypeDescription> GetTypes<T>() => GetTypes( typeof( T ) );

	/// <summary>
	/// Get all types
	/// </summary>
	public IEnumerable<TypeDescription> GetTypes() => typedata.Values;

	/// <summary>
	/// Find the description for templated type
	/// </summary>
	public TypeDescription GetType<T>() => GetType( typeof( T ) );


	/// <summary>
	/// Find the description type
	/// </summary>
	public bool TryGetType( Type t, out TypeDescription typeDescription )
	{
		return typedata.TryGetValue( t, out typeDescription );
	}

	/// <summary>
	/// Find the description type
	/// </summary>
	public bool TryGetType<T>( out TypeDescription typeDescription ) => TryGetType( typeof( T ), out typeDescription );

	/// <summary>
	/// Find a TypeDescription by name
	/// </summary>
	public TypeDescription GetType( string name, bool exactFullName = false ) => GetType( null, name, false, exactFullName );

	/// <summary>
	/// Find a TypeDescription by name
	/// </summary>
	public TypeDescription GetTypeByIdent( int ident ) => typedata.Values.FirstOrDefault( x => x.Identity == ident );

	/// <summary>
	/// Find a <see cref="MemberDescription"/> by its <see cref="MemberDescription.Identity"/>
	/// </summary>
	public MemberDescription GetMemberByIdent( int ident )
	{
		return members.GetValueOrDefault( ident, default );
	}



	/// <summary>
	/// Find a TypeDescription that derives from <paramref name="baseType"/>, by name
	/// </summary>
	[Obsolete( "Use GetType with the arguments the other way around" )]
	public TypeDescription GetType( string name, Type baseType ) => GetType( baseType, name, false );

	/// <summary>
	/// Performs <see cref="Type.GetGenericArguments"/> with access control checks.
	/// Will throw if any arguments aren't in the whitelist.
	/// </summary>
	/// <param name="genericType">Constructed generic type to get the arguments of</param>
	public Type[] GetGenericArguments( Type genericType )
	{
		if ( !genericType.IsConstructedGenericType )
		{
			throw new ArgumentException( "Expected a generic instance type.", nameof( genericType ) );
		}

		var args = genericType.GetGenericArguments();

		foreach ( var arg in args )
		{
			AssertType( arg );
		}

		return args;
	}

	/// <summary>
	/// Return true if this type contains this attribute
	/// </summary>
	public bool HasAttribute<T>( Type type ) where T : System.Attribute
	{
		if ( !typedata.TryGetValue( type, out var data ) )
			return false;

		return data.Attributes.OfType<T>().Any();
	}

	/// <summary>
	/// Check if all properties of this class instance pass their <see cref="ValidationAttribute"/>.
	/// </summary>
	/// <param name="obj">Object to test.</param>
	/// <returns>True if all properties pass their validity checks (or if there are no checks), false otherwise.</returns>
	public bool CheckValidationAttributes<T>( T obj ) where T : class
	{
		return CheckValidationAttributes( obj, out _ );
	}

	/// <summary>
	/// Check if all properties of this class instance pass their <see cref="ValidationAttribute"/>.
	/// </summary>
	/// <param name="obj">Object to test.</param>
	/// <param name="errors">string array of first invalid obj property error</param>
	/// <returns>True if all properties pass their validity checks (or if there are no checks), false otherwise.</returns>
	public bool CheckValidationAttributes<T>( T obj, out string[] errors ) where T : class
	{
		var type = GetType<T>();

		foreach ( var prop in type.Properties )
		{
			var valid = prop.CheckValidationAttributes( obj, out errors );
			if ( !valid ) return false;
		}

		errors = [];
		return true;
	}


	/// <summary>
	/// Get a SerializedObject version of this object
	/// </summary>
	public SerializedObject GetSerializedObject( object target )
	{
		ArgumentNullException.ThrowIfNull( target, "target" );

		var so = SerializedCollection.Create( target.GetType() );
		if ( so is not null )
		{
			so.SetTargetObject( target, null );
			so.PropertyToObject = PropertyToObject;
			return so;
		}

		var t = GetType( target.GetType() );
		if ( t == null ) throw new System.Exception( $"Can't serialize object type '{target.GetType()}'" );

		return new TypeSerializedObject( target, t );
	}

	internal SerializedObject PropertyToObject( SerializedProperty property )
	{
		var targetType = GetType( property.PropertyType );

		if ( targetType is null )
			return null;

		property.CreateObjectValue();

		var getTarget = () => property.GetValue<object>();
		var value = getTarget();
		if ( value is null ) return null;

		// get type from the object, incase we're a derived type.
		targetType = GetType( value.GetType() );

		return new TypeSerializedObject( getTarget, targetType, property );
	}

	/// <summary>
	/// Gets a SerializedObject version of a value retrieved from a function.
	/// </summary>
	public SerializedObject GetSerializedObject( Func<object> fetchTarget, TypeDescription typeDescription, SerializedProperty parent = null )
	{
		// Some extra safety here, since this is public
		object SafeFetchTarget()
		{
			var value = fetchTarget();

			if ( value is not null && !typeDescription.TargetType.IsInstanceOfType( value ) )
			{
				throw new Exception( $"Type mismatch, expected '{typeDescription.FullName}' but found '{value.GetType().FullName}'." );
			}

			return value;
		}

		var value = SafeFetchTarget();
		if ( value is not null )
		{
			var so = SerializedCollection.Create( value?.GetType() );
			if ( so is not null )
			{
				so.ParentProperty = parent;
				so.SetTargetObject( value, parent );
				so.PropertyToObject = PropertyToObject;
				return so;
			}
		}

		return new TypeSerializedObject( (Func<object>)SafeFetchTarget, typeDescription, parent );
	}

	/// <summary>
	/// Get a SerializedObject version of this type of object, but data is stored in a dictionary
	/// </summary>
	internal SerializedObject GetSerializedObjectDictionary<T>( CaseInsensitiveDictionary<string> target ) where T : class
	{
		return GetSerializedObjectDictionary( typeof( T ), target );
	}

	/// <summary>
	/// Get a SerializedObject version of this type of object, but data is stored in a dictionary
	/// </summary>
	internal SerializedObject GetSerializedObjectDictionary( Type type, CaseInsensitiveDictionary<string> target )
	{
		ArgumentNullException.ThrowIfNull( target, "target" );
		ArgumentNullException.ThrowIfNull( type, "type" );

		var t = GetType( type );
		if ( t == null ) throw new System.Exception( $"Can't serialize object type" );

		return new DictionarySerializedObject( target, t );
	}

	/// <summary>
	/// Get a class describing the values of an enum
	/// </summary>
	public EnumDescription GetEnumDescription( Type enumType )
	{
		if ( !enumType.IsEnum ) throw new System.Exception( $"Can't get enum description for non-enum type" );

		// cache me
		return new EnumDescription( enumType );
	}

	/// <summary>
	/// Get a describtion of an enum value. This is useful if your enum values are decorated with attributes that you want to read, for example.
	/// </summary>
	public EnumDescription.Entry GetEnumDescription<T>( T enumValue ) where T : Enum
	{
		var ed = GetEnumDescription( typeof( T ) );
		if ( ed is null ) return default;
		return ed.GetEntry( enumValue );
	}

	/// <summary>
	/// Create a serialized property that uses a getter and setter
	/// </summary>
	public SerializedProperty CreateProperty<T>( string title, Func<T> get, Action<T> set, Attribute[] attributes = null, SerializedObject parent = null )
	{
		var prop = new ActionBasedSerializedProperty<T>( title, title, "", get, set, attributes, parent );
		prop.PropertyToObject = PropertyToObject;

		return prop;
	}

	/// <summary>
	/// Create a serialized property from a SerializedObject
	/// </summary>
	public SerializedProperty CreateProperty<T>( string title, SerializedObject so, Attribute[] attributes = null, SerializedObject parent = null )
	{
		var prop = new ActionBasedSerializedProperty<T>( title, title, "", () => (T)so.Targets.First(), t => { }, attributes, parent );
		prop.PropertyToObject = o => so;

		return prop;
	}
}

