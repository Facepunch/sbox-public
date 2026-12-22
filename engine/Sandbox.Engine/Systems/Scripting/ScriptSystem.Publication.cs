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
	private Assembly[] _registeredAssemblies = [];
	// Registration can throw before the hotloader sees the new assembly. Keep its actual outgoing generation.
	private Assembly[] _watchedAssemblies = [];
	private bool _publishingAssembly;
	private static readonly ConstructorInfo SourceLocationConstructor = typeof( SourceLocationAttribute ).GetConstructor( [typeof( string ), typeof( int )] );
	private static readonly ConstructorInfo DescriptionConstructor = typeof( DescriptionAttribute ).GetConstructor( [typeof( string )] );

	// Results belong to the original Type. Migrating keys can collide with an already cached
	// incoming type and preserve stale attribute metadata across assembly generations.
	[SkipHotload]
	private static readonly ConditionalWeakTable<Type, object> CodeGeneratorAttributeCache = new();
	private static readonly object BoxedTrue = true;
	private static readonly object BoxedFalse = false;

	private static bool IsCodeGeneratorAttribute( Type type ) =>
		ReferenceEquals( CodeGeneratorAttributeCache.GetValue( type, static t => t.IsDefined( typeof( CodeGeneratorAttribute ), true ) ? BoxedTrue : BoxedFalse ), BoxedTrue );

	/// <summary>
	/// Scans distinct custom attribute constructors in the assembly metadata and only visits members
	/// when a contract may need rejecting. Networking wrappers require named files.
	/// </summary>
	private static unsafe bool CanSkipAttributeScan( Assembly assembly, bool namedFiles )
	{
		if ( assembly is null || assembly.IsDynamic || !assembly.TryGetRawMetadata( out var blob, out int length ) )
		{
			return false;
		}
		try
		{
			var reader = new MetadataReader( blob, length );
			var syncConstructors = new Dictionary<EntityHandle, bool>();
			var module = assembly.ManifestModule;
			foreach ( var handle in reader.CustomAttributes )
			{
				var attribute = reader.GetCustomAttribute( handle );
				var ctor = attribute.Constructor;
				if ( !syncConstructors.TryGetValue( ctor, out bool isSync ) )
				{
					if ( module.ResolveMember( MetadataTokens.GetToken( ctor ) ) is not { DeclaringType: { } attrType } )
					{
						return false;
					}

					if ( IsCodeGeneratorAttribute( attrType ) && !(namedFiles && TypeLibraryScriptResolver.IsNetworkingAttribute( attrType )) )
					{
						return false;
					}

					isSync = attrType == typeof( SyncAttribute );
					syncConstructors.Add( ctor, isSync );
				}

				// Only a Sync on the indexer itself needs the source-aware validation below.
				if ( isSync && attribute.Parent.Kind == HandleKind.PropertyDefinition )
				{
					var property = reader.GetPropertyDefinition( (PropertyDefinitionHandle)attribute.Parent );
					var signature = reader.GetBlobReader( property.Signature );
					signature.ReadSignatureHeader();
					if ( signature.ReadCompressedInteger() != 0 )
					{
						return false;
					}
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
		bool namedFiles = _publishingNamedFiles || _namedFiles.Count > 0;
		bool skipAttributeScan = !_registeredAssemblies.Contains( update.Assembly ) && CanSkipAttributeScan( update.Assembly, namedFiles );

		HashSet<string> existingNames = null;
		if ( update.Types.Count > 4 )
		{
			existingNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			foreach ( var library in _libraries )
			{
				foreach ( var existing in library.GetTypes() )
				{
					if ( _registeredAssemblies.Contains( existing.TargetType.Assembly ) )
					{
						continue;
					}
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
					if ( existing is not null && !_registeredAssemblies.Contains( existing.TargetType.Assembly ) )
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
					var attributeType = attribute.AttributeType;
					if ( !IsCodeGeneratorAttribute( attributeType ) )
					{
						continue;
					}

					if ( !TypeLibraryScriptResolver.IsNetworkingAttribute( attributeType ) )
					{
						throw new NotSupportedException( $"[{attributeType.Name}] requires C# code generation and is not supported on script declarations. Use a native component base for this contract." );
					}

					if ( !namedFiles )
					{
						throw new NotSupportedException( $"[{attributeType.Name}] requires a named script file. Use LoadFile or LoadFiles." );
					}

					if ( member is PropertyInfo indexer && indexer.GetIndexParameters().Length != 0 )
					{
						throw new ScriptNetworkWrappers.SyncIndexerException( indexer, update.Metadata );
					}
				}
			}
		}
	}

	private void RemoveRegisteredAssemblies()
	{
		foreach ( var library in _libraries )
		{
			foreach ( var assembly in _registeredAssemblies )
			{
				library.RemoveAssembly( assembly );
			}
		}
		_registeredAssemblies = [];
	}

	private void UnregisterAssembly()
	{
		RemoveRegisteredAssemblies();
		if ( _watchedAssemblies.Length > 0 )
		{
			_context.ReplaceScriptAssembly( _watchedAssemblies, null );
			_watchedAssemblies = [];
		}
	}

	/// <summary>
	/// Publishes new types without migrating live instances. A separate image also needs to be
	/// watched so a subsequent replacement can migrate its instances and static fields.
	/// </summary>
	private void AddTypes( IReadOnlyList<Type> types )
	{
		if ( types.Count == 0 )
		{
			return;
		}

		var assembly = types[0].Assembly;
		if ( !_registeredAssemblies.Contains( assembly ) )
		{
			// Catalog IDs must survive consolidation into the primary assembly and match a client
			// that received all files in one publication.
			TypeDescription.SetIdentityAssemblyName( assembly, _registeredAssemblies[0].GetName().Name );
			// An exception during registration can still leave some types visible to a library.
			_registeredAssemblies = [.. _registeredAssemblies, assembly];
		}
		foreach ( var library in _libraries )
		{
			library.AddTypes( types, true );
		}
		if ( !_watchedAssemblies.Contains( assembly ) )
		{
			var error = _context.ReplaceScriptAssembly( [], assembly );
			_watchedAssemblies = [.. _watchedAssemblies, assembly];
			if ( error is not null )
			{
				ExceptionDispatchInfo.Throw( error );
			}
		}
		Module.InvalidateAssemblyBindings();
	}

	/// <summary>
	/// Registers the replacement before migration so static initializers can find their own types.
	/// Recovery uses the images actually queued to the hotloader, even after a partial publication.
	/// </summary>
	private void ReplaceAssembly( Assembly previous, Assembly incoming )
	{
		RemoveRegisteredAssemblies();
		_registeredAssemblies = [incoming];
		_publishingAssembly = true;
		try
		{
			foreach ( var library in _libraries )
			{
				library.AddAssembly( incoming, true );
			}

			var migrationError = _context.ReplaceScriptAssembly( _watchedAssemblies, incoming );
			_watchedAssemblies = _registeredAssemblies;
			if ( migrationError is not null )
			{
				ExceptionDispatchInfo.Throw( migrationError );
			}
		}
		finally
		{
			_publishingAssembly = false;
		}
	}
}
