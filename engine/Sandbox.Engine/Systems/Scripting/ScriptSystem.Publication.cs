using Sandbox.Internal;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Sandbox;

public sealed partial class ScriptSystem
{
	private readonly HashSet<TypeLibrary> _libraries = new();
	private Assembly _assembly;
	// Registration can throw before the hotloader sees the new assembly. Keep its actual outgoing generation.
	private Assembly _watchedAssembly;
	private bool _publishingAssembly;
	private static readonly ConstructorInfo SourceLocationConstructor = typeof( SourceLocationAttribute ).GetConstructor( [typeof( string ), typeof( int )] );
	private static readonly ConstructorInfo DescriptionConstructor = typeof( DescriptionAttribute ).GetConstructor( [typeof( string )] );

	/// <summary>
	/// Generated delegate caches belong to one publication. Require ordinary hotload to reset them,
	/// including when an edit only changes another file in the module.
	/// </summary>
	private static bool CanReuseAssembly( Assembly assembly )
	{
		if ( !MayContainSkipHotloadAttribute( assembly ) ) return true;
		return !assembly.GetTypes()
			.SelectMany( type => type.GetFields( BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly ) )
			.Any( field => typeof( Delegate ).IsAssignableFrom( field.FieldType ) && field.IsDefined( typeof( SkipHotloadAttribute ), false ) );
	}

	private static unsafe bool MayContainSkipHotloadAttribute( Assembly assembly )
	{
		if ( assembly is null || assembly.IsDynamic || !assembly.TryGetRawMetadata( out var blob, out int length ) )
		{
			return true;
		}
		try
		{
			var reader = new MetadataReader( blob, length );
			foreach ( var handle in reader.TypeReferences )
			{
				var typeRef = reader.GetTypeReference( handle );
				if ( reader.StringComparer.Equals( typeRef.Name, nameof( SkipHotloadAttribute ) ) )
				{
					return true;
				}
			}
			return false;
		}
		finally
		{
			GC.KeepAlive( assembly );
		}
	}

	/// <summary>
	/// Includes mapped source coordinates so changing a line directive refreshes published navigation metadata.
	/// </summary>
	private static (string Path, int Line, string Summary) DeclarationAttributesKey( Breen.ScriptDeclarationMetadata declaration ) =>
		(declaration.MappedFilePath, declaration.MappedLine, declaration.Summary);

	/// <summary>
	/// Emits source navigation and documentation into the same CLR metadata as authored attributes.
	/// </summary>
	private static void DeclarationAttributes( Breen.ScriptDeclarationMetadata declaration, Breen.ScriptAttributeWriter writer )
	{
		if ( !declaration.AttributeNames.Any( name => name is "Sandbox.Internal.SourceLocation" or "Sandbox.Internal.SourceLocationAttribute" ) )
		{
			writer.Write( SourceLocationConstructor, declaration.MappedFilePath, declaration.MappedLine );
		}

		if ( declaration.Summary is { } summary && !declaration.AttributeNames.Any( name => name is "Description" or "DescriptionAttribute"
			or "Sandbox.Description" or "Sandbox.DescriptionAttribute" ) )
		{
			writer.Write( DescriptionConstructor, summary );
		}
	}

	private static readonly ConditionalWeakTable<Type, object> CodeGeneratorAttributeCache = new();
	private static readonly object BoxedTrue = true;
	private static readonly object BoxedFalse = false;

	private static bool IsCodeGeneratorAttribute( Type type ) =>
		ReferenceEquals( CodeGeneratorAttributeCache.GetValue( type, static t => t.IsDefined( typeof( CodeGeneratorAttribute ), true ) ? BoxedTrue : BoxedFalse ), BoxedTrue );

	/// <summary>
	/// Scans distinct custom attribute constructors in the assembly metadata so large script assemblies
	/// with no code-generator attributes avoid per-member reflection allocation.
	/// </summary>
	private static unsafe bool HasNoCodeGeneratorAttributes( Assembly assembly )
	{
		if ( assembly is null || assembly.IsDynamic || !assembly.TryGetRawMetadata( out var blob, out int length ) )
		{
			return false;
		}
		try
		{
			var reader = new MetadataReader( blob, length );
			var checkedCtors = new HashSet<EntityHandle>();
			var module = assembly.ManifestModule;
			foreach ( var handle in reader.CustomAttributes )
			{
				var ctor = reader.GetCustomAttribute( handle ).Constructor;
				if ( !checkedCtors.Add( ctor ) ) continue;
				if ( module.ResolveMember( MetadataTokens.GetToken( ctor ) ) is not { DeclaringType: { } attrType } )
				{
					return false;
				}
				if ( IsCodeGeneratorAttribute( attrType ) )
				{
					return false;
				}
			}
			return true;
		}
		catch
		{
			return false;
		}
		finally
		{
			GC.KeepAlive( assembly );
		}
	}

	/// <summary>
	/// Checks names and unsupported code-generation contracts before replacing the current assembly.
	/// </summary>
	private void ValidateUpdate( Breen.PreparedScriptUpdate update )
	{
		_libraries.Add( _context.TypeLibrary );
		if ( _context == Engine.GlobalContext.Game && TypeLibrary.Editor is not null )
		{
			_libraries.Add( TypeLibrary.Editor );
		}

		bool hasIncoming = _resolver.IncomingAssemblies.Count > 0;
		// Appended types still need validation when publication reuses the previous assembly.
		bool skipAttributeScan = !ReferenceEquals( update.Assembly, _assembly ) && HasNoCodeGeneratorAttributes( update.Assembly );

		HashSet<string> existingNames = null;
		if ( update.Types.Count > 4 )
		{
			existingNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			foreach ( var library in _libraries )
			{
				foreach ( var existing in library.GetTypes() )
				{
					if ( existing.TargetType.Assembly == _assembly ) continue;
					if ( existing.FullName is not null ) existingNames.Add( existing.FullName );
					foreach ( var alias in existing.Aliases ) existingNames.Add( alias );
				}
			}
		}

		foreach ( var type in update.Types )
		{
			if ( hasIncoming && _resolver.IncomingAssemblies.Any( assembly => assembly.GetType( type.FullName ) is not null ) )
			{
				throw new InvalidOperationException( $"A type named '{type.FullName}' is already declared in an incoming C# assembly." );
			}

			if ( existingNames is null || existingNames.Contains( type.FullName ) )
			{
				foreach ( var library in _libraries )
				{
					var existing = library.GetType( type.FullName, exactFullName: true );
					if ( existing is not null && existing.TargetType.Assembly != _assembly )
					{
						throw new InvalidOperationException( $"A type named '{type.FullName}' is already registered." );
					}
				}
			}

			if ( skipAttributeScan && type.Module == update.Assembly.ManifestModule ) continue;

			foreach ( var member in type.GetMembers( BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly ).Prepend( type ) )
			{
				foreach ( var attribute in member.GetCustomAttributesData() )
				{
					if ( IsCodeGeneratorAttribute( attribute.AttributeType ) )
					{
						if ( (_publishingGeneratedFiles || _namedFiles.Count > 0) && TypeLibraryScriptResolver.IsNetworkingAttribute( attribute.AttributeType ) ) continue;
						throw new NotSupportedException( $"[{attribute.AttributeType.Name}] requires C# code generation and is not supported on script declarations. Use a native component base for this contract." );
					}
				}
			}
		}
	}

	private void UnregisterAssembly()
	{
		if ( _assembly is null ) return;

		foreach ( var library in _libraries )
		{
			library.RemoveAssembly( _assembly );
		}
		if ( _watchedAssembly is not null )
		{
			_context.ReplaceScriptAssembly( _watchedAssembly, null );
			_watchedAssembly = null;
		}
		_assembly = null;
	}

	/// <summary>
	/// Registers types that more scripts added to the current assembly. Nothing was replaced, so there is
	/// nothing to migrate: the types that were already there are the same types.
	/// </summary>
	private void AddTypes( IReadOnlyList<Type> types )
	{
		foreach ( var library in _libraries )
		{
			library.AddTypes( types, true );
		}
		// Names that resolved to nothing a moment ago now resolve to these types.
		Module.InvalidateAssemblyBindings();
	}

	/// <summary>
	/// Replaces the real CLR assembly through ordinary hotload before executing startup code.
	/// TypeLibrary discovers members and attributes through its existing assembly registration path.
	/// </summary>
	private void ReplaceAssembly( Assembly previous, Assembly incoming )
	{
		// A fresh module can replace an assembly left by an interrupted publication.
		previous ??= _assembly;
		foreach ( var library in _libraries )
		{
			if ( previous is not null )
			{
				library.RemoveAssembly( previous );
			}
		}

		_assembly = incoming;
		_publishingAssembly = true;
		try
		{
			// Register the incoming types before the swap. Migration can run a script type's static
			// initializer, by creating an instance or carrying a static value across, and that
			// initializer must be able to find its own type in the type library.
			foreach ( var library in _libraries )
			{
				library.AddAssembly( incoming, true );
			}

			var migrationError = _context.ReplaceScriptAssembly( _watchedAssembly, incoming );
			_watchedAssembly = incoming;
			// Recovery must replace the queued generation even if migration stopped before walking its references.
			if ( migrationError is not null ) ExceptionDispatchInfo.Throw( migrationError );
		}
		finally
		{
			_publishingAssembly = false;
		}
	}
}
