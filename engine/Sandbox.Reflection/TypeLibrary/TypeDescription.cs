using Sandbox.Internal;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace Sandbox;

/// <summary>
/// Describes a type. We use this class to wrap and return <see cref="System.Type">System.Type</see>'s that are safe to interact with.
///
/// Returned by <see cref="Internal.TypeLibrary"/>.
/// </summary>
[SkipHotload]
public sealed class TypeDescription : ISourceLineProvider
{
	internal readonly Internal.TypeLibrary library;

	/// <summary>
	/// The type this class describes.
	/// </summary>
	public Type TargetType { get; private set; }

	/// <summary>
	/// The base type. This can return null if the type isn't in the type library!
	/// </summary>
	public TypeDescription BaseType => TargetType.BaseType is not null ? library.GetType( TargetType.BaseType ) : null;

	/// <summary>
	/// Whether the class is valid or not, i.e. whether the type still exists.
	/// </summary>
	public bool IsValid { get; private set; }

	/// <summary>
	/// Changes whenever this description's members or attributes are refreshed, including
	/// updates that preserve the underlying CLR type.
	/// </summary>
	public int Revision { get; private set; }

	/// <summary>
	/// Is from an assembly that was whitelist tested, so it can't have any bad stuff in it.
	/// We can feel happy to expose all members in these assemblies.
	/// </summary>
	internal bool IsDynamicAssembly { get; set; }

	/// <summary>
	/// Attributes that we, and our bases, implement
	/// </summary>
	internal List<System.Attribute> Attributes = new();

	/// <summary>
	/// Attributes that we implement directly
	/// </summary>
	internal List<System.Attribute> OwnAttributes = new();

	/// <summary>
	/// All members (methods, properties, etc) of this type.
	/// </summary>
	public MemberDescription[] Members { get; private set; }

	/// <summary>
	/// Members (methods, properties, etc) declared by exactly this type, and not inherited.
	/// </summary>
	public MemberDescription[] DeclaredMembers { get; private set; }

	/// <summary>
	/// All methods of this type.
	/// </summary>
	public MethodDescription[] Methods { get; private set; }

	/// <summary>
	/// Overloaded operators and conversions exposed by this type. These are also included in Methods and Members.
	/// </summary>
	public MethodDescription[] Operators { get; private set; }

	/// <summary>
	/// All properties of this type.
	/// </summary>
	public PropertyDescription[] Properties { get; private set; }

	/// <summary>
	/// All fields on this type.
	/// </summary>
	public FieldDescription[] Fields { get; private set; }

	/// <summary>
	/// True if the target type is an interface
	/// </summary>
	public bool IsInterface => TargetType.IsInterface;

	/// <summary>
	/// True if the target type is an enum
	/// </summary>
	public bool IsEnum => TargetType.IsEnum;

	/// <summary>
	/// True if the target type is static
	/// </summary>
	public bool IsStatic => TargetType.IsAbstract && TargetType.IsSealed;

	/// <summary>
	/// True if the target type is a class
	/// </summary>
	public bool IsClass => TargetType.IsClass;

	/// <summary>
	/// True if the target type is a value
	/// </summary>
	public bool IsValueType => TargetType.IsValueType;

	/// <summary>
	/// Gets a value indicating whether the System.Type is abstract and must be overridden.
	/// </summary>
	public bool IsAbstract => TargetType.IsAbstract;

	/// <summary>
	/// Name of this type.
	/// </summary>
	public string Name => TargetType.Name;

	/// <summary>
	/// Namespace of this type.
	/// </summary>
	public string Namespace => TargetType.Namespace;

	/// <summary>
	/// Full name of this type.
	/// </summary>
	public string FullName => TargetType.FullName;

	/// <summary>
	/// Preferred name to use when serializing this type.
	/// </summary>
	internal string SerializedName => _useClassNameWhenSerializing ? ClassName : FullName;

	/// <inheritdoc cref="DisplayInfo.Name"/>
	public string Title => displayInfo.Name;

	/// <inheritdoc cref="DisplayInfo.Description"/>
	public string Description => displayInfo.Description;

	/// <inheritdoc cref="DisplayInfo.Icon"/>
	public string Icon => displayInfo.Icon;

	/// <inheritdoc cref="DisplayInfo.Group"/>
	public string Group => displayInfo.Group;

	/// <inheritdoc cref="DisplayInfo.Order"/>
	public int Order => displayInfo.Order;

	/// <summary>
	/// Tags are set via the [Tag] attribute
	/// </summary>
	public string[] Tags { get; internal set; }

	/// <inheritdoc cref="DisplayInfo.Alias"/>
	public string[] Aliases => displayInfo.Alias;

	/// <summary>
	/// An integer that represents this type. Based off the class name.
	/// </summary>
	public int Identity { get; internal set; }

	/// <summary>
	/// A string representing this class name. Historically this was provided by [Library( classname )].
	/// If no special name is provided, this will be type.Name.
	/// </summary>
	public string ClassName => displayInfo.ClassName;

	/// <summary>
	/// The line number of this member
	/// </summary>
	public int SourceLine { get; internal set; }

	/// <summary>
	/// The file containing this member
	/// </summary>
	public string SourceFile { get; internal set; }

	string ISourcePathProvider.Path => SourceFile;
	int ISourceLineProvider.Line => SourceLine;

	DisplayInfo displayInfo;

	private bool _useClassNameWhenSerializing;
	private bool _hasInheritableAttributes;
	private Dictionary<MemberInfo, MemberDescription> _declaredByDefinition;
	private MemberDescription[] _inheritableMembers;
	private Func<MemberInfo, bool> _exposePrivateMemberHook;

	internal string NormalizedFullName { get; private set; }

	internal bool TryGetDeclaredMember( MemberInfo definition, out MemberDescription member )
	{
		if ( _declaredByDefinition is not null )
		{
			return _declaredByDefinition.TryGetValue( definition, out member );
		}

		member = null;
		return false;
	}

	internal static string NormalizeTypeFullName( string fullName )
	{
		if ( fullName is null )
		{
			return null;
		}

		int arity = fullName.IndexOf( '`' );
		string stripped = arity >= 0 ? fullName[..arity] : fullName;
		return stripped.Replace( '+', '.' );
	}

	// Assembly.GetName() allocates and takes a global culture lock, which is far too slow to call per member.
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, string> AssemblyNames = new();

	/// <summary>
	/// Allows registered primitives and dates to format using the current culture and an optional format string.
	/// </summary>
	static bool IsPrimitiveToString( MethodInfo method )
	{
		var type = method.DeclaringType;
		if ( type is null || (!type.IsPrimitive && type != typeof( DateTime )) || !TypeLibrary.IsIntrinsicType( type ) )
		{
			return false;
		}

		var parameters = method.GetParameters();
		return parameters.Length == 0
			|| (parameters.Length == 1 && parameters[0].ParameterType == typeof( string ));
	}

	/// <summary>
	/// Pointers and function pointers anywhere in a method's parameters or return type, or a property's indexer.
	/// </summary>
	static bool HasPointerSignature( MemberInfo member )
	{
		static bool IsPointerLike( Type type )
		{
			while ( type.HasElementType )
			{
				if ( type.IsPointer ) return true;
				type = type.GetElementType();
			}

			return type.IsFunctionPointer;
		}

		return member switch
		{
			MethodInfo method => IsPointerLike( method.ReturnType ) || method.GetParameters().Any( p => IsPointerLike( p.ParameterType ) ),
			MethodBase method => method.GetParameters().Any( p => IsPointerLike( p.ParameterType ) ),
			PropertyInfo property => IsPointerLike( property.PropertyType ) || property.GetIndexParameters().Any( p => IsPointerLike( p.ParameterType ) ),
			FieldInfo field => IsPointerLike( field.FieldType ),
			_ => false
		};
	}

	/// <summary>
	/// Applies the catalog's member policy, including constructors supplied separately by consumers.
	/// </summary>
	internal bool ShouldExposeMember( MemberInfo member )
	{
		// |               |  public  | protected | private |
		// |---------------|---------|-----------|---------|
		// | package.*/*   |    ✅   |     ✅    |    ✅   |
		// | Sandbox.*/*   |    ✅   |     ✅    |    ❌   |
		// | System.*/*    |    ✅   |     ❌    |    ❌   |
		//
		// Note: only intrinsic types from System.* are included

		// Ignore compiler generated fields, except for event backing fields
		if ( member is FieldInfo fielda && fielda.HasAttribute( typeof( CompilerGeneratedAttribute ) ) )
		{
			if ( fielda.GetEventInfo() is null )
			{
				return false;
			}
		}

		// Ignore compiler generated properties, such as a record's EqualityContract
		if ( member is PropertyInfo propa && propa.HasAttribute( typeof( CompilerGeneratedAttribute ) ) )
			return false;

		if ( member is MethodInfo methodInfo )
		{
			// Very special case, destructors implement this as a virtual that automatically calls base destructors
			// Some destructors such as ~WeakReference() have unsafe behaviour
			// And there is no reason to explicitly call Object.Finalize for something
			if ( methodInfo.Name == "Finalize" ) return false;

			// Operators are callable members. Other special methods (such as accessors) are represented separately.
			if ( methodInfo.IsSpecialName && MethodDescription.ClassifyOperator( methodInfo ) == OperatorKind.None ) return false;
			if ( methodInfo.Name == "GetType" && methodInfo.DeclaringType == typeof( object ) ) return false;

			// A builder's string conversions are part of its API, including the substring overload.
			if ( methodInfo.Name == "ToString" && methodInfo.DeclaringType != typeof( System.Text.StringBuilder ) && !IsPrimitiveToString( methodInfo ) )
			{
				return false;
			}

			if ( methodInfo.Name == "Equals" ) return false;
			if ( methodInfo.Name == "GetHashCode" ) return false;

			// Generated by the compiler for hotloading added fields
			if ( methodInfo.IsDefined( typeof( AddedFieldInitializerAttribute ), false ) ) return false;
		}

		// Assume we're a System or something else if we're not package or Sandbox
		var assembly = member.DeclaringType.Assembly;

		//
		// This could be a bit shitty. We're looking at the derived types, so we try to
		// get the derived type here. What if that type isn't in the library yet? I'll tell you
		// what, we just fucked up. That's what.
		//
		if ( TargetType.Assembly == assembly )
		{
			// This is a dynamic assembly, allow anything
			if ( IsDynamicAssembly )
				return true;
		}
		else
		{
			// this assembly is dynamic, allow anything
			var dt = library.GetType( member.DeclaringType );
			if ( dt is not null && dt.IsDynamicAssembly ) return true;
		}

		var asmName = AssemblyNames.GetValue( assembly, static a => a.GetName().Name! );

		//
		// Keeping this around because we can't totally rely on the above. But the above is needed.
		// One instance is when loading the game assemblies in a unittest.. the assemblies don't have
		// package. at the start. And we're not gonna check whether we're running a unit test in here..
		// because that's putting us in a house of card spagetti code situation again.
		//
		if ( asmName.StartsWith( "package." ) )
			return true;

		var isSystemType = !asmName.StartsWith( "Sandbox.", StringComparison.OrdinalIgnoreCase );

		// If we're not a Sandbox.* assembly, we're either something like System.* or SkiaSharp.* etc.
		// Only intrinsic types are allowed from these.
		if ( isSystemType && !TypeLibrary.ShouldExposePublicSystemMember( member ) )
		{
			return false;
		}

		// MethodDescription.Invoke goes through reflection, which takes an IntPtr for a pointer parameter,
		// so a framework member such as StringBuilder.Append( char*, int ) would read any address
		if ( isSystemType && HasPointerSignature( member ) )
		{
			return false;
		}

		//
		// Members with [Expose] or [ActionGraphInclude] are always exposed
		//
		if ( member.HasAttribute( typeof( ExposeAttribute ) ) )
			return true;

		if ( member.HasAttribute( typeof( ActionGraphIncludeAttribute ) ) )
			return true;

		// An internal engine type can inherit [Expose] from a public base, but its own plain public members aren't API
		if ( !isSystemType && IsExposedOnlyByInheritance( member.DeclaringType ) && !IsAnnotated( member ) && !IsOverride( member ) )
			return library.ShouldExposePrivateMember?.Invoke( member ) ?? false;

		//
		// Sandbox.* and intrinsic types from System.* - allow public and protected (family)
		//

		if ( member is MethodBase method )
		{
			if ( method.IsPublic ) return true;
			if ( !isSystemType && method.IsFamily ) return true;
		}

		if ( member is PropertyInfo property )
		{
			// should be able to access get if public
			if ( property.GetMethod?.IsPublic ?? false ) return true;

			if ( (property.GetMethod?.IsPublic ?? true) && (property.SetMethod?.IsPublic ?? true) ) return true;
			if ( !isSystemType && (property.GetMethod?.IsFamily ?? true) && (property.SetMethod?.IsFamily ?? true) ) return true;
		}

		if ( member is FieldInfo field )
		{
			if ( field.IsPublic ) return true;
			if ( !isSystemType && field.IsFamily ) return true;
		}

		return library.ShouldExposePrivateMember?.Invoke( member ) ?? false;
	}

	static bool IsExposedOnlyByInheritance( Type type ) => !type.IsVisible && !DeclaresExposure( type );

	// Attributes beyond the compiler's and the docs the code generator adds, such as [Property], [Sync] or [Rpc]
	static bool IsAnnotated( MemberInfo member ) => member.CustomAttributes.Any( x => x.AttributeType.Namespace?.StartsWith( "System" ) != true
		&& x.AttributeType != typeof( DescriptionAttribute ) && x.AttributeType != typeof( Sandbox.Internal.SourceLocationAttribute ) );

	static bool IsOverride( MemberInfo member ) => (member as MethodInfo ?? (member as PropertyInfo)?.GetMethod ?? (member as PropertyInfo)?.SetMethod) is { } method
		&& method.GetBaseDefinition().DeclaringType != method.DeclaringType;

	static bool DeclaresExposure( Type type ) => System.Attribute.IsDefined( type, typeof( ExposeAttribute ), false )
		|| System.Attribute.IsDefined( type, typeof( LibraryAttribute ), false )
		|| (type.IsNestedPublic && DeclaresExposure( type.DeclaringType ));

	internal static TypeDescription Create( TypeLibrary typeLibrary, Type type, bool dynamicAssembly, TypeDescription target, ConcurrentDictionary<Type, DisplayInfo> baseDisplays = null )
	{
		target ??= new TypeDescription( typeLibrary );

		target.Init( type, dynamicAssembly, baseDisplays );


		return target;
	}

	internal TypeDescription( Internal.TypeLibrary lib )
	{
		IsValid = true;
		library = lib;
	}

	// A script can span multiple CLR images while keeping one serialized type identity.
	private static readonly ConditionalWeakTable<Assembly, string> IdentityAssemblyNames = new();

	internal static void SetIdentityAssemblyName( Assembly image, string name )
	{
		IdentityAssemblyNames.AddOrUpdate( image, name );
	}

	internal static string GetIdentityAssemblyAlias( Assembly image )
	{
		return IdentityAssemblyNames.TryGetValue( image, out var name ) ? name : null;
	}

	internal static int GetTypeIdentity( Type type )
	{
		var name = GetIdentityAssemblyAlias( type.Assembly ) ?? type.Assembly.FullName.Split( "," ).FirstOrDefault();
		return $"{type.FullName},{name}".FastHash();
	}

	/// <summary>
	/// This needs to generate a unique string per member on a type.
	/// </summary>
	internal static string GetMemberIdentity( MemberInfo info )
	{
		return $"{info.DeclaringType}/{info}";
	}

	private void Init( Type type, bool dynamicAssembly, ConcurrentDictionary<Type, DisplayInfo> baseDisplays )
	{
		IsValid = true;
		TargetType = type;
		IsDynamicAssembly = dynamicAssembly;
		NormalizedFullName = NormalizeTypeFullName( type.FullName );
		Identity = GetTypeIdentity( type );
		GenericArguments = type.GetGenericArguments();
		Interfaces = type.GetInterfaces();

		// Reset cached factory so it recompiles against the new Type after hotload
		_parameterlessFactory = null;
		_parameterlessFactoryResolved = false;

		Dictionary<string, MemberDescription> previousPool = null;
		if ( Members is not null )
		{
			foreach ( var prev in Members )
			{
				if ( ReferenceEquals( prev.TypeDescription, this ) && prev.Ident is { } prevIdent )
				{
					previousPool ??= new Dictionary<string, MemberDescription>();
					previousPool[prevIdent] = prev;
				}
			}
		}

		var exposePrivateHook = library.ShouldExposePrivateMember;
		List<MemberDescription> created;

		if ( !type.IsInterface && type.BaseType is { IsGenericType: false } directBase
			&& library.TryGetType( directBase, out var directBaseDesc )
			&& directBaseDesc.IsValid && directBaseDesc._inheritableMembers is { } baseInheritable
			&& ReferenceEquals( directBaseDesc._exposePrivateMemberHook, exposePrivateHook ) )
		{
			created = BuildMembersFromBase( type, baseInheritable, previousPool );
		}
		else
		{
			created = BuildMembersFullScan( type, previousPool, exposePrivateHook );
		}

		created.Sort( static ( a, b ) => a.SourceLine.CompareTo( b.SourceLine ) );
		Members = created.ToArray();

		int declaredCount = 0;
		int methodCount = 0;
		int operatorCount = 0;
		int propertyCount = 0;
		int fieldCount = 0;
		int inheritableCount = 0;
		bool canBeSubclassed = !type.IsSealed;

		for ( int i = 0; i < Members.Length; i++ )
		{
			var m = Members[i];
			if ( ReferenceEquals( m.TypeDescription, this ) && m.MemberInfo.DeclaringType == type )
			{
				declaredCount++;
			}

			if ( canBeSubclassed && m.IsInheritable )
			{
				inheritableCount++;
			}

			if ( m is MethodDescription md )
			{
				methodCount++;
				if ( md.IsOperator ) operatorCount++;
			}
			else if ( m is PropertyDescription )
			{
				propertyCount++;
			}
			else if ( m is FieldDescription )
			{
				fieldCount++;
			}
		}

		DeclaredMembers = declaredCount > 0 ? new MemberDescription[declaredCount] : Array.Empty<MemberDescription>();
		Methods = methodCount > 0 ? new MethodDescription[methodCount] : Array.Empty<MethodDescription>();
		Operators = operatorCount > 0 ? new MethodDescription[operatorCount] : Array.Empty<MethodDescription>();
		Properties = propertyCount > 0 ? new PropertyDescription[propertyCount] : Array.Empty<PropertyDescription>();
		Fields = fieldCount > 0 ? new FieldDescription[fieldCount] : Array.Empty<FieldDescription>();
		MemberDescription[] inheritableMembers = canBeSubclassed
			? (inheritableCount > 0 ? new MemberDescription[inheritableCount] : Array.Empty<MemberDescription>())
			: null;

		int di = 0, mi = 0, oi = 0, pi = 0, fi = 0, ii = 0;
		for ( int i = 0; i < Members.Length; i++ )
		{
			var m = Members[i];
			if ( ReferenceEquals( m.TypeDescription, this ) && m.MemberInfo.DeclaringType == type )
			{
				DeclaredMembers[di++] = m;
			}

			if ( inheritableMembers is not null && m.IsInheritable )
			{
				inheritableMembers[ii++] = m;
			}

			if ( m is MethodDescription md )
			{
				Methods[mi++] = md;
				if ( md.IsOperator ) Operators[oi++] = md;
			}
			else if ( m is PropertyDescription pd )
			{
				Properties[pi++] = pd;
			}
			else if ( m is FieldDescription fd )
			{
				Fields[fi++] = fd;
			}
		}

		if ( canBeSubclassed )
		{
			var declaredByDefinition = new Dictionary<MemberInfo, MemberDescription>( DeclaredMembers.Length, MetadataDefinitionComparer.Instance );
			var typeModule = type.Module;
			foreach ( var m in DeclaredMembers )
			{
				if ( m.IsRuntimeMember && m.MemberInfo.Module == typeModule )
				{
					declaredByDefinition.TryAdd( m.MemberInfo, m );
				}
			}

			_declaredByDefinition = declaredByDefinition;
			_inheritableMembers = inheritableMembers;
		}
		else
		{
			_declaredByDefinition = null;
			_inheritableMembers = null;
		}

		_exposePrivateMemberHook = exposePrivateHook;

		CaptureAttributes();
		displayInfo = DisplayInfo.ForMember( type, true, Attributes, baseDisplays );
		Revision++;
	}

	/// <summary>
	/// Reflects only members declared directly on <paramref name="type"/> and shares immutable inherited
	/// <see cref="MemberDescription"/> instances directly from the base type description.
	/// </summary>
	private List<MemberDescription> BuildMembersFromBase( Type type, MemberDescription[] baseInheritable, Dictionary<string, MemberDescription> previousPool )
	{
		var declared = type.GetMembers( BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly );
		var created = new List<MemberDescription>( declared.Length + baseInheritable.Length );
		HashSet<MemberInfo> overriddenBaseDefinitions = null;
		HashSet<string> declaredPropertyNames = null;
		int exposedIndex = 0;

		for ( int i = 0; i < declared.Length; i++ )
		{
			var x = declared[i];
			if ( x is not (MethodInfo or PropertyInfo or FieldInfo) )
			{
				continue;
			}

			if ( x is MethodInfo { IsVirtual: true } vm && (vm.Attributes & MethodAttributes.NewSlot) == 0 )
			{
				var baseDef = vm.GetBaseDefinition();
				overriddenBaseDefinitions ??= new HashSet<MemberInfo>( MetadataDefinitionComparer.Instance );
				overriddenBaseDefinitions.Add( baseDef );
			}
			else if ( x is PropertyInfo property )
			{
				declaredPropertyNames ??= new HashSet<string>( StringComparer.Ordinal );
				declaredPropertyNames.Add( property.Name );
			}

			if ( !ShouldExposeMember( x ) )
			{
				continue;
			}

			AddReflectedMember( created, x, previousPool, null, exposedIndex++ );
		}

		for ( int i = 0; i < baseInheritable.Length; i++ )
		{
			var baseMember = baseInheritable[i];

			if ( overriddenBaseDefinitions is not null )
			{
				if ( baseMember is MethodDescription { BaseDefinition: { } mDef } && overriddenBaseDefinitions.Contains( mDef ) )
				{
					continue;
				}
				if ( baseMember is PropertyDescription pDesc )
				{
					if ( pDesc.BaseGetDefinition is { } gDef && overriddenBaseDefinitions.Contains( gDef ) )
					{
						continue;
					}
					if ( pDesc.BaseSetDefinition is { } sDef && overriddenBaseDefinitions.Contains( sDef ) )
					{
						continue;
					}
				}
			}

			// An override or a hiding declaration has its own storage
			bool isEvent = baseMember is FieldDescription { IsInheritableEvent: true };
			if ( isEvent && ContainsName( declared, baseMember.Name ) )
			{
				continue;
			}

			// Properties also hide by name and signature. Ask reflection only when a declaration could hide this one.
			bool mayBeHidden = baseMember is PropertyDescription && declaredPropertyNames?.Contains( baseMember.Name ) == true;
			MemberInfo derivedInfo = null;
			if ( !baseMember.CanShareDirectly || mayBeHidden )
			{
				// Reflection doesn't return an event's private field through a derived type
				derivedInfo = isEvent ? baseMember.MemberInfo : FindInheritedMember( type, baseMember );
				if ( derivedInfo is null ) continue;
			}

			if ( baseMember.CanShareDirectly )
			{
				created.Add( baseMember );
				continue;
			}

			var borrowed = baseMember.CanBeSharedWith( derivedInfo ) ? baseMember : null;
			AddReflectedMember( created, derivedInfo, previousPool, borrowed, exposedIndex++ );
		}

		return created;
	}

	private static MemberInfo FindInheritedMember( Type derivedType, MemberDescription baseMember )
	{
		var baseInfo = baseMember.MemberInfo;
		if ( baseInfo is null )
		{
			return null;
		}

		var candidates = derivedType.GetMember( baseMember.Name, baseInfo.MemberType, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance );
		for ( int i = 0; i < candidates.Length; i++ )
		{
			var candidate = candidates[i];
			if ( candidate.HasSameMetadataDefinitionAs( baseInfo ) )
			{
				return candidate;
			}
		}

		return null;
	}

	private static bool ContainsName( MemberInfo[] members, string name )
	{
		foreach ( var member in members )
		{
			if ( member.Name == name ) return true;
		}

		return false;
	}

	/// <summary>
	/// Finds the private fields storing events that <paramref name="type"/> inherits. Reflection only returns
	/// private fields from the type that declares them, even when the event itself is inherited.
	/// These are only candidates, which can include engine fields. <see cref="ShouldExposeMember"/> decides by the
	/// declaring type, so a game type can't expose an engine event's field.
	/// </summary>
	private static List<MemberInfo> FindInheritedEventFields( Type type )
	{
		const BindingFlags declaredOnly = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

		List<MemberInfo> found = null;

		for ( var current = type.BaseType; current is not null; current = current.BaseType )
		{
			var declared = current.GetMembers( declaredOnly );
			foreach ( var member in declared )
			{
				if ( member is not EventInfo { AddMethod: { IsPrivate: false, IsStatic: false } } ) continue;

				foreach ( var candidate in declared )
				{
					if ( candidate is not FieldInfo field || field.Name != member.Name || field.GetEventInfo() is null ) continue;
					if ( IsHidden( type, field ) ) continue;

					found ??= new List<MemberInfo>();
					found.Add( field );
				}
			}
		}

		return found;

		static bool IsHidden( Type type, FieldInfo field )
		{
			for ( var current = type; current is not null && current != field.DeclaringType; current = current.BaseType )
			{
				if ( ContainsName( current.GetMembers( declaredOnly ), field.Name ) ) return true;
			}

			return false;
		}
	}

	private List<MemberDescription> BuildMembersFullScan( Type type, Dictionary<string, MemberDescription> previousPool, Func<MemberInfo, bool> exposePrivateHook )
	{
		var allMembers = type.GetMembers( BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static );
		if ( FindInheritedEventFields( type ) is { } eventFields )
		{
			allMembers = [.. allMembers, .. eventFields];
		}

		Dictionary<Type, TypeDescription> baseDescs = CollectBaseDescriptions( type );
		var created = new List<MemberDescription>( allMembers.Length );
		int exposedIndex = 0;

		for ( int i = 0; i < allMembers.Length; i++ )
		{
			var x = allMembers[i];
			if ( x is not (MethodInfo or PropertyInfo or FieldInfo) )
			{
				continue;
			}

			MemberDescription inherited = null;
			var declaringType = x.DeclaringType;

			if ( declaringType != type && baseDescs is not null && baseDescs.TryGetValue( declaringType, out var baseDesc )
				&& !declaringType.IsGenericType && x.Module == baseDesc.TargetType.Module
				&& ReferenceEquals( baseDesc._exposePrivateMemberHook, exposePrivateHook ) )
			{
				if ( !baseDesc.TryGetDeclaredMember( x, out inherited ) )
				{
					continue;
				}

				if ( inherited.CanShareDirectly && inherited.CanBeSharedWith( x ) )
				{
					created.Add( inherited );
					continue;
				}

				if ( !inherited.CanBeSharedWith( x ) )
				{
					inherited = null;
				}
			}
			else
			{
				if ( !ShouldExposeMember( x ) )
				{
					continue;
				}

				if ( declaringType != type && library.TryGetType( declaringType, out var fallbackBase ) && fallbackBase.IsValid
					&& fallbackBase.TryGetDeclaredMember( x, out var candidate ) && candidate.CanBeSharedWith( x ) )
				{
					if ( candidate.CanShareDirectly )
					{
						created.Add( candidate );
						continue;
					}

					inherited = candidate;
				}
			}

			AddReflectedMember( created, x, previousPool, inherited, exposedIndex++ );
		}

		return created;
	}

	private void AddReflectedMember( List<MemberDescription> created, MemberInfo info,
		Dictionary<string, MemberDescription> previousPool, MemberDescription inherited, int orderIndex )
	{
		// Only re-initialising after hotload matches members by identity. Otherwise the member builds it when first asked.
		string ident = previousPool is null ? null : StringPool.Get( GetMemberIdentity( info ) );

		MemberDescription previous = null;
		if ( ident is not null ) previousPool.TryGetValue( ident, out previous );

		var member = MemberDescription.Create( this, info, previous, inherited );
		if ( member is null ) return;

		member.Ident = ident;
		if ( member.SourceLine == 0 )
		{
			member.SourceLine = orderIndex;
		}

		created.Add( member );
	}

	/// <summary>
	/// Collects already-registered base type descriptions along the inheritance chain so derived types
	/// can borrow inherited member metadata by definition without re-scanning base reflection attributes.
	/// </summary>
	Dictionary<Type, TypeDescription> CollectBaseDescriptions( Type type )
	{
		Dictionary<Type, TypeDescription> bases = null;

		for ( var current = type.BaseType; current is not null; current = current.BaseType )
		{
			if ( library.TryGetType( current, out var baseDesc ) && baseDesc.IsValid && baseDesc._declaredByDefinition is not null )
			{
				bases ??= new Dictionary<Type, TypeDescription>();
				bases[current] = baseDesc;
			}
		}

		return bases;
	}

	/// <param name="reinitialiseLater">This description is kept to be re-initialised if its type comes back, which matches members by <see cref="MemberDescription.Ident"/>.</param>
	internal void Dispose( bool reinitialiseLater = false )
	{
		foreach ( var attr in Attributes )
		{
			if ( attr is ITypeAttribute ita )
			{
				try
				{
					ita.TypeUnregister();
				}
				catch ( System.Exception e )
				{
					// Cheeky but we definitely want to print a warning for this
					Logging.GetLogger( "Type Library" ).Warning( e, $"Exception when calling {attr.GetType()}.TypeUnregister()" );
				}
			}
		}

		//
		// clear the member info so hotload isn't gonna find anything and shit itself.
		// Never dispose shared inherited MemberDescriptions owned by a base TypeDescription.
		//
		foreach ( var member in Members ?? Array.Empty<MemberDescription>() )
		{
			if ( ReferenceEquals( member.TypeDescription, this ) )
			{
				if ( reinitialiseLater ) member.MaterializeIdent();
				member.Dispose();
			}
		}

		//TargetType = null; // no! HotloadUpgrader needs it!
		_declaredByDefinition = null;
		_inheritableMembers = null;
		_exposePrivateMemberHook = null;
		IsValid = false;
	}

	void CaptureAttributes()
	{
		OwnAttributes.Clear();
		Attributes.Clear();

		_useClassNameWhenSerializing = false;

		HashSet<string> tags = null;

		// Get our attributes
		var attributes = TargetType.GetCustomAttributes<System.Attribute>( false );

		OwnAttributes.AddRange( attributes );
		Attributes.AddRange( OwnAttributes );

		// and any base attributes that we're allowed to inherit
		if ( TargetType.BaseType != null )
		{
			if ( !library.TryGetType( TargetType.BaseType, out var baseDesc ) || !baseDesc.IsValid || baseDesc._hasInheritableAttributes )
			{
				var baseAttributes = TargetType.BaseType.GetCustomAttributes<System.Attribute>( true ).Where( x => x is not IUninheritable );
				Attributes.AddRange( baseAttributes );
			}
		}

		_hasInheritableAttributes = false;
		foreach ( var attr in Attributes )
		{
			if ( attr is not IUninheritable )
			{
				_hasInheritableAttributes = true;
			}
			if ( attr is ITypeAttribute ita )
			{
				ita.TargetType = TargetType;
				library.PostAddCallbacks.Enqueue( () => ita.TypeRegister() );
			}

			if ( attr is TagAttribute tag )
			{
				foreach ( var n in tag.EnumerateValues() )
				{
					tags ??= new();
					tags.Add( n.ToLower() );
				}
			}
		}

		SourceLine = 0;
		SourceFile = null;

		if ( OwnAttributes.OfType<SourceLocationAttribute>().MinBy( x => x.Path.Length ) is { } sourceLocation )
		{
			SourceLine = sourceLocation.Line;
			SourceFile = sourceLocation.Path;
		}

		foreach ( var attr in OwnAttributes )
		{
			// TODO: decide if we want to always serialize as the [ClassName], then we can get rid of the ".comp" check
			if ( attr is ClassNameAttribute className && className.Value?.EndsWith( ".comp", StringComparison.OrdinalIgnoreCase ) is true )
			{
				_useClassNameWhenSerializing = true;
			}
		}

		Tags = tags?.ToArray() ?? Array.Empty<string>();
	}

	/// <summary>
	/// Returns true if this is named the passed name, either through classname, target class name or an alias
	/// </summary>
	/// <param name="name">The name to check</param>
	/// <param name="exactFullName">If true, only the exact full name or aliases will match.</param>
	public bool IsNamed( string name, bool exactFullName = false )
	{
		if ( string.Equals( name, displayInfo.Fullname, StringComparison.OrdinalIgnoreCase ) )
			return true;

		// Avoid allocating a capturing predicate for every catalog candidate, including types without aliases.
		foreach ( var alias in Aliases )
		{
			if ( string.Equals( name, alias, StringComparison.OrdinalIgnoreCase ) )
			{
				return true;
			}
		}

		if ( exactFullName ) return false;

		if ( string.Equals( name, ClassName, StringComparison.OrdinalIgnoreCase ) )
			return true;

		return string.Equals( Name, name, StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>
	/// Returns the first attribute of given type, if any are present.
	/// </summary>
	public T GetAttribute<T>( bool inherited = false ) where T : Attribute
	{
		return (inherited ? Attributes : OwnAttributes).OfType<T>().FirstOrDefault();
	}

	/// <summary>
	/// Returns all attributes of given type, if any are present.
	/// </summary>
	public IEnumerable<T> GetAttributes<T>( bool inherited = false ) where T : Attribute
	{
		return (inherited ? Attributes : OwnAttributes).OfType<T>();
	}

	/// <summary>
	/// Returns true if the class has this attribute
	/// </summary>
	public bool HasAttribute<T>( bool inherited = true ) where T : Attribute
	{
		return (inherited ? Attributes : OwnAttributes).OfType<T>().Any();
	}

	/// <summary>
	/// True if we have this tag.
	/// </summary>
	public bool HasTag( string tag ) => Tags.Contains( tag );

	/// <summary>
	/// Get property by name (will not find static properties)
	/// </summary>
	public PropertyDescription GetProperty( string name ) => Properties.FirstOrDefault( x => !x.IsStatic && x.IsNamed( name ) );

	/// <summary>
	/// Get static property by name
	/// </summary>
	public PropertyDescription GetStaticProperty( string name ) => Properties.FirstOrDefault( x => x.IsStatic && x.IsNamed( name ) );

	/// <summary>
	/// Get field by name (will not find static fields)
	/// </summary>
	internal FieldDescription GetField( string name ) => Fields.FirstOrDefault( x => !x.IsStatic && x.IsNamed( name ) );

	/// <summary>
	/// Get value by field or property name (will not find static members)
	/// </summary>
	public object GetValue( object instance, string name )
	{
		return GetValue( instance, name, false, out _ );
	}

	/// <summary>
	/// Get value by field or property name, and which type the member is declared to store (will not find static members)
	/// </summary>
	public object GetStaticValue( string name )
	{
		return GetValue( null, name, true, out _ );
	}

	/// <summary>
	/// Get value by field or property name, and which type the member is declared to store
	/// </summary>
	internal object GetValue( object instance, string name, bool isStatic, out Type memberType )
	{
		var member = Members.FirstOrDefault( x => x.IsStatic == isStatic && x.IsNamed( name ) );

		switch ( member )
		{
			case PropertyDescription pd:
				memberType = pd.PropertyType;
				return pd.GetValue( instance );
			case FieldDescription fd:
				memberType = fd.FieldType;
				return fd.GetValue( instance );
			default:
				memberType = null;
				return default;
		}
	}

	/// <summary>
	/// Set value by field or property name (will not set static members)
	/// </summary>
	public bool SetValue( object instance, string name, object value )
	{
		return SetValue( instance, name, value, false );
	}

	/// <summary>
	/// Set static value by field or property name
	/// </summary>
	public bool SetStaticValue( string name, object value )
	{
		return SetValue( null, name, value, true );
	}

	internal bool SetValue( object instance, string name, object value, bool isStatic )
	{
		var member = Members.Where( x => x.IsStatic == isStatic && x.IsNamed( name ) ).FirstOrDefault();
		if ( member is null ) return default;

		if ( member is PropertyDescription pd )
		{
			pd.SetValue( instance, value );
			return true;
		}

		if ( member is FieldDescription fd )
		{
			fd.SetValue( instance, value );
			return true;
		}

		return default;
	}

	/// <summary>
	/// Get a method by name (will not find static methods)
	/// </summary>
	public MethodDescription GetMethod( string name ) => Methods.FirstOrDefault( x => !x.IsStatic && x.IsNamed( name ) );


	/// <summary>
	/// Get a method by name (will not find static methods)
	/// </summary>
	public MethodDescription GetStaticMethod( string name ) => Methods.FirstOrDefault( x => x.IsStatic && x.IsNamed( name ) );

	/// <summary>
	/// True if we're a generic type
	/// </summary>
	public bool IsGenericType => TargetType.IsGenericType;

	/// <summary>
	/// If we're a generic type this will return our generic parameters.
	/// </summary>
	// PAIN DAY TODO: Rename to GenericParameters, since this will never be a constructed generic type
	public Type[] GenericArguments { get; private set; }

	/// <summary>
	/// If we implement any interfaces they will be here
	/// </summary>
	public Type[] Interfaces { get; private set; }

	/// <summary>
	/// Compiled factory delegate for parameterless construction.
	/// Avoids Activator.CreateInstance + DefaultBinder overhead on every call.
	/// </summary>
	private Func<object> _parameterlessFactory;
	private bool _parameterlessFactoryResolved;

	private Func<object> GetParameterlessFactory()
	{
		if ( _parameterlessFactoryResolved )
			return _parameterlessFactory;

		_parameterlessFactoryResolved = true;

		if ( TargetType.IsAbstract || TargetType.IsInterface )
			return null;

		var ctor = TargetType.GetConstructor( Type.EmptyTypes );
		if ( ctor is null )
			return null;

		_parameterlessFactory = Expression.Lambda<Func<object>>(
			Expression.Convert( Expression.New( ctor ), typeof( object ) )
		).Compile();

		return _parameterlessFactory;
	}

	/// <summary>
	/// Create an instance of this class, return it as a T.
	/// If it can't be cast to a T we won't create it and will return null.
	/// </summary>
	public T Create<T>( object[] args = null )
	{
		var type = typeof( T );

		if ( !TargetType.IsAssignableTo( type ) )
			return default;

		if ( args is null or { Length: 0 } )
		{
			var factory = GetParameterlessFactory();
			if ( factory is not null )
				return (T)factory();
		}

		return (T)System.Activator.CreateInstance( TargetType, args );
	}


	/// <summary>
	/// Create an instance of this class using generic arguments
	/// We're going to assume you know what you're doing here and let it throw any exceptions it wants.
	/// </summary>
	public T CreateGeneric<T>( Type[] typeArgs = null, object[] args = null )
	{
		// PAIN DAY TODO: maybe typeArguments shouldn't have a default value? Why do we allow null?

		var genericType = MakeGenericType( typeArgs );
		if ( genericType is null ) return default;

		// create a new type
		return (T)System.Activator.CreateInstance( genericType, args );
	}

	/// <summary>
	/// For generic type definitions, create a type by substituting the given types for each type parameter.
	/// Returns null if any of the type arguments violate the generic constraints.
	/// </summary>
	public Type MakeGenericType( Type[] inargs )
	{
		// make a copy of the type args so they can't change them on a thread while we're validating
		var typeArgs = inargs?.ToArray();

		//
		// Check that all the types are safe for us to instantiate.
		//
		foreach ( var arg in typeArgs )
		{
			library.AssertType( arg );
		}

		// Validate generic constraints
		var genericParams = TargetType.GetGenericArguments();
		if ( genericParams.Length != typeArgs.Length )
			return null;

		for ( int i = 0; i < genericParams.Length; i++ )
		{
			var param = genericParams[i];
			var arg = typeArgs[i];
			var attributes = param.GenericParameterAttributes;

			// Check reference type constraint (class)
			if ( (attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0 )
			{
				if ( arg.IsValueType )
					return null;
			}

			// Check value type constraint (struct)
			if ( (attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0 )
			{
				if ( !arg.IsValueType || Nullable.GetUnderlyingType( arg ) != null )
					return null;
			}

			// Check new() constraint
			if ( (attributes & GenericParameterAttributes.DefaultConstructorConstraint) != 0 )
			{
				if ( !arg.IsValueType && arg.GetConstructor( Type.EmptyTypes ) == null )
					return null;
			}

			// Check managed/unmanaged constraints via attributes
			foreach ( var constraintAttr in param.GetCustomAttributes( false ) )
			{
				var attrType = constraintAttr.GetType();

				// Check for 'unmanaged' constraint
				if ( attrType.Name == "IsUnmanagedAttribute" )
				{
					if ( !SandboxedUnsafe.IsAcceptablePod( arg ) )
						return null;
				}
			}

			// Check base type and interface constraints
			var constraints = param.GetGenericParameterConstraints();
			foreach ( var constraint in constraints )
			{
				// Constraints using the type's own parameters (where T : IFoo<T>) are checked by the runtime below
				if ( constraint.ContainsGenericParameters )
					continue;

				if ( !constraint.IsAssignableFrom( arg ) )
					return null;
			}
		}

		try
		{
			return TargetType.MakeGenericType( typeArgs );
		}
		catch ( ArgumentException )
		{
			// An argument breaks a constraint
			return null;
		}
	}


	public override string ToString() => TargetType.FullName;


}
