using Sandbox.Internal;

namespace Sandbox;

/// <summary>
/// Wraps <see cref="MemberInfo">MemberInfo</see> but with caching and sandboxing.
///
/// Returned by <see cref="Internal.TypeLibrary"/> and <see cref="Sandbox.TypeDescription"/>.
/// </summary>
[SkipHotload]
public class MemberDescription : ISourceLineProvider, IMemberNameProvider, ITitleProvider, ICategoryProvider
{
	readonly TypeLibrary library;
	internal MemberInfo MemberInfo;
	internal DisplayInfo displayInfo;
	internal bool HasMemberAttribute { get; private set; }
	private int _attributeSourceLine;

	/// <summary>
	/// Whether derived types inherit this member when reflecting instance members.
	/// </summary>
	internal virtual bool IsInheritable => !IsStatic;

	/// <summary>
	/// Whether a derived <see cref="TypeDescription"/> can reuse this exact instance directly
	/// without allocating a derived wrapper.
	/// </summary>
	internal virtual bool CanShareDirectly => !HasMemberAttribute && Attributes is not null;

	/// <summary>
	/// Whether this member has a real CLR reflection handle that can be embedded in
	/// compiled expressions. Logical members must use their virtual reflection accessors.
	/// </summary>
	internal bool IsRuntimeMember => MemberInfo?.GetType().Assembly == typeof( Type ).Assembly;

	/// <summary>
	/// The type that we're a member of
	/// </summary>
	public TypeDescription TypeDescription { get; protected set; }

	/// <summary>
	/// The type that actually defined this member. This may be different from <see cref="TypeDescription"/> if this member is inherited from a base class.
	/// </summary>
	public TypeDescription DeclaringType
	{
		get => library.GetType( MemberInfo.DeclaringType );
	}

	string _ident;

	/// <summary>
	/// Unique identifier based on full name. Built on first use: only re-initialising a description after hotload reads it.
	/// </summary>
	internal string Ident
	{
		get => _ident ??= MemberInfo is { } info ? StringPool.Get( TypeDescription.GetMemberIdentity( info ) ) : null;
		set => _ident = value;
	}

	/// <summary>
	/// Name of this type member.
	/// </summary>
	public string Name { get; private set; }

	/// <summary>
	/// An integer that represents this member. Based off its type and name.
	/// </summary>
	public int Identity { get; private set; }

	/// <summary>
	/// Display name or title of this type member.
	/// </summary>
	public string Title => displayInfo.Name;

	/// <summary>
	/// Description of this type member. This usually provided from the summary XML comment above the definition.
	/// </summary>
	public string Description => displayInfo.Description;

	/// <summary>
	/// The icon for this, if provided via the [Icon] attribute
	/// </summary>
	public string Icon => displayInfo.Icon;

	/// <summary>
	/// The group - usually provided via the [Group] attribute
	/// </summary>
	public string Group => displayInfo.Group;

	/// <summary>
	/// If this is marked as [ReadOnly]
	/// </summary>
	public bool ReadOnly => displayInfo.ReadOnly;

	/// <summary>
	/// The display order - usually provided via the [Order] attribute
	/// </summary>
	public int Order => displayInfo.Order;

	/// <summary>
	/// Tags are usually provided via the [Tags] attribute
	/// </summary>
	public string[] Tags { get; internal set; }

	/// <summary>
	/// Aliases allow this to be found by alternative names.
	/// </summary>
	public string[] Aliases => displayInfo.Alias;

	/// <summary>
	/// Attributes on this member
	/// </summary>
	public Attribute[] Attributes { get; internal set; }

	/// <summary>
	/// Access the full DisplayInfo for this type. This is faster than creating the DisplayInfo every time we need it.
	/// </summary>
	public DisplayInfo GetDisplayInfo() => displayInfo;

	/// <summary>
	/// True if static
	/// </summary>
	public bool IsStatic { get; protected set; }

	/// <summary>
	/// True if publicly accessible
	/// </summary>
	public bool IsPublic { get; protected set; }

	/// <inheritdoc cref="MethodBase.IsFamily"/>
	public bool IsFamily { get; protected set; }

	// Inherited members keep the rules of the type that declared them, not of the derived description.
	internal bool IsDeclaredInDynamicAssembly => DeclaringType?.IsDynamicAssembly == true;

	/// <summary>
	/// True if we're a method
	/// </summary>
	public virtual bool IsMethod => false;

	/// <summary>
	/// True if we're a property
	/// </summary>
	public virtual bool IsProperty => false;

	/// <summary>
	/// True if we're a field
	/// </summary>
	public virtual bool IsField => false;

	/// <summary>
	/// The line number of this member
	/// </summary>
	public int SourceLine { get; internal set; }

	/// <summary>
	/// The file containing this member
	/// </summary>
	public string SourceFile { get; internal set; }

	string ISourcePathProvider.Path => SourceFile ?? TypeDescription?.SourceFile;
	int ISourceLineProvider.Line => SourceLine;
	string IMemberNameProvider.MemberName => Name;

	string ITitleProvider.Value => Title;
	string ICategoryProvider.Value => Group;

	internal MemberDescription( TypeLibrary tl )
	{
		library = tl;
	}

	protected void Init( MemberInfo x )
	{
		MemberInfo = x;
		Name = StringPool.Get( MemberInfo.Name );

		CaptureAttributes( MemberInfo );

		displayInfo = DisplayInfo.ForMember( x, false, Attributes );

		Identity = GetIdentityHash();
	}

	/// <summary>
	/// Take the reflection data of the base type's description of this inherited member, instead of capturing our own copies.
	/// <see cref="TypeDescription"/>, <see cref="Identity"/> and <see cref="MemberInfo"/> stay ours: the member stays reflected
	/// through our own type, as it is without sharing, so it equals the member reflection gives for that type (script
	/// permissions compare members that way).
	/// </summary>
	protected void InitFrom( MemberInfo member, MemberDescription inherited )
	{
		MemberInfo = member;
		Name = inherited.Name;
		Attributes = inherited.Attributes;
		Tags = inherited.Tags;
		displayInfo = inherited.displayInfo;
		HasMemberAttribute = false;
		_attributeSourceLine = inherited._attributeSourceLine;
		SourceLine = inherited._attributeSourceLine;
		SourceFile = inherited.SourceFile;

		Identity = GetIdentityHash();
	}

	/// <summary>
	/// Whether a derived type can borrow this description's data for <paramref name="member"/>, the same member reflected through the derived type.
	/// Not when an attribute points back at its <see cref="MemberDescription"/>.
	/// </summary>
	internal virtual bool CanBeSharedWith( MemberInfo member )
	{
		return MemberInfo is { } info && info.HasSameMetadataDefinitionAs( member )
			&& Attributes is not null && !HasMemberAttribute;
	}

	/// <summary>
	/// Generate a unique hash to identity this member.
	/// </summary>
	/// <returns></returns>
	protected virtual int GetIdentityHash()
	{
		return FastHashJoined( TypeDescription.FullName, Name );
	}

	/// <summary>
	/// The <see cref="SandboxSystemExtensions.FastHash(string)"/> of <paramref name="parts"/> joined with '.', without building the string.
	/// </summary>
	internal static int FastHashJoined( params ReadOnlySpan<string> parts )
	{
		int length = parts.Length - 1;
		foreach ( var part in parts )
		{
			length += part?.Length ?? 0;
		}

		char[] rented = null;
		Span<char> buffer = length <= 256 ? stackalloc char[256] : (rented = System.Buffers.ArrayPool<char>.Shared.Rent( length ));

		int position = 0;
		for ( int i = 0; i < parts.Length; i++ )
		{
			if ( i > 0 ) buffer[position++] = '.';

			var part = parts[i];
			if ( part is null ) continue;

			part.CopyTo( buffer[position..] );
			position += part.Length;
		}

		var hash = (int)Sandbox.Hashing.XxHash3.HashToUInt64( System.Runtime.InteropServices.MemoryMarshal.AsBytes( buffer[..position] ) );

		if ( rented is not null )
		{
			System.Buffers.ArrayPool<char>.Shared.Return( rented );
		}

		return hash;
	}

	public override string ToString() => MemberInfo.ToString();

	protected void CaptureAttributes( MemberInfo member )
	{
		HashSet<string> tags = null;

		SourceLine = 0;
		SourceFile = null;
		_attributeSourceLine = 0;
		HasMemberAttribute = false;

		// TODO: why not inherit? we lose [RequireComponentAttribute] from base classes
		// Reflection hands back a new Attribute[] each call, which we keep rather than copy
		var attributes = member.GetCustomAttributes( typeof( Attribute ), false );
		foreach ( var attr in attributes )
		{
			if ( attr is IMemberAttribute ma )
			{
				ma.MemberDescription = this;
				HasMemberAttribute = true;
			}

			if ( attr is TagAttribute tag )
			{
				foreach ( var n in tag.EnumerateValues() )
				{
					tags ??= new();
					tags.Add( n.ToLower() );
				}
			}

			if ( attr is SourceLocationAttribute location && SourceFile is null )
			{
				SourceLine = location.Line;
				_attributeSourceLine = location.Line;
				SourceFile = location.Path;
			}
		}

		Tags = tags?.ToArray() ?? Array.Empty<string>();
		Attributes = attributes.Length == 0 ? Array.Empty<Attribute>()
			: attributes as Attribute[] ?? Array.ConvertAll( attributes, x => (Attribute)x );
	}

	/// <summary>
	/// Build <see cref="Ident"/> while <see cref="MemberInfo"/> is still set, for a description that will be re-initialised.
	/// </summary>
	internal void MaterializeIdent() => _ = Ident;

	/// <summary>
	/// Utility function to check whether this string matches this type. Will search name and classname.
	/// </summary>
	public bool IsNamed( string name )
	{
		if ( string.Equals( name, Name, StringComparison.OrdinalIgnoreCase ) )
			return true;

		if ( displayInfo.ClassName != null && string.Equals( name, displayInfo.ClassName, StringComparison.OrdinalIgnoreCase ) )
			return true;

		if ( displayInfo.Fullname != null && string.Equals( name, displayInfo.Fullname, StringComparison.OrdinalIgnoreCase ) )
			return true;

		return false;
	}

	/// <summary>
	/// Returns true if Tags contains this tag
	/// </summary>
	public bool HasTag( string tag ) => Tags.Contains( tag );

	/// <summary>
	/// TODO - create MethodDescription?
	/// </summary>
	internal static MemberDescription Create( TypeDescription td, MemberInfo member, MemberDescription previous, MemberDescription inherited )
	{
		return member switch
		{
			MethodInfo mi => MethodDescription.Create( mi, td, previous, inherited as MethodDescription ),
			PropertyInfo pi => PropertyDescription.Create( pi, td, previous, inherited as PropertyDescription ),
			FieldInfo fi => FieldDescription.Create( fi, td, previous, inherited as FieldDescription ),
			_ => null //new MemberDescription( member ) { TypeDescription = td };
		};
	}

	/// <summary>
	/// Whether or not this has at least one of the specified attribute.
	/// </summary>
	public bool HasAttribute<T>() where T : System.Attribute
	{
		return GetCustomAttribute<T>() is not null;
	}

	/// <summary>
	/// Whether or not this has at least one of the specified attribute.
	/// </summary>
	public bool HasAttribute( Type t )
	{
		return Attributes?.Any( x => t.IsAssignableFrom( x.GetType() ) ) ?? false;
	}

	/// <summary>
	/// Returns the first of Attributes of the passed in type. Or null.
	/// </summary>
	public T GetCustomAttribute<T>() where T : System.Attribute
	{
		var attributes = Attributes;
		if ( attributes is null ) return null;

		foreach ( var attribute in attributes )
		{
			if ( attribute is T t )
				return t;
		}

		return null;
	}

	internal virtual void Dispose()
	{
		MemberInfo = null;
		Attributes = null;
	}
}
