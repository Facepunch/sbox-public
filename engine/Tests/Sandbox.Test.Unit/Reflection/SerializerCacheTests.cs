using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace ReflectionTests;

[TestClass]
[DoNotParallelize]
public class SerializerCacheTests
{
	/// <summary>A type in a collectible assembly, as a game's types are.</summary>
	[MethodImpl( MethodImplOptions.NoInlining )]
	static Type CollectibleType()
	{
		var assembly = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( "SerializerCacheGame" ), AssemblyBuilderAccess.RunAndCollect );
		var module = assembly.DefineDynamicModule( "SerializerCacheGame" );
		var type = module.DefineType( "GameData", TypeAttributes.Public | TypeAttributes.Class );
		type.DefineDefaultConstructor( MethodAttributes.Public );
		return type.CreateType();
	}

	static bool Cached( JsonSerializerOptions options, Type type )
	{
		var method = typeof( JsonSerializerOptions ).GetMethod( "TryGetTypeInfoCached", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( method, "System.Text.Json keeps its type metadata where this looks" );
		return (bool)method.Invoke( options, [type, null] );
	}

	/// <summary>
	/// A long-lived serializer options instance keeps its metadata for a game type it serialized, holding the type (so its
	/// assembly can't unload) until the caches are emptied. Emptying them lets go of it; serializing again still works.
	/// </summary>
	[TestMethod]
	public void SerializerMetadataForCollectibleTypesIsForgotten()
	{
		var game = CollectibleType();
		Assert.IsTrue( game.Assembly.IsCollectible );

		var options = new JsonSerializerOptions { WriteIndented = true };
		Assert.AreEqual( "{}", JsonSerializer.Serialize( Activator.CreateInstance( game ), game, options ) );
		Assert.IsTrue( Cached( options, game ), "the options cached what they worked out about the game type" );

		Assert.IsTrue( Sandbox.ReflectionUtility.ForgetSerializerTypes() );
		Assert.IsFalse( Cached( options, game ), "nothing about the game type is left" );

		Assert.AreEqual( "{}", JsonSerializer.Serialize( Activator.CreateInstance( game ), game, options ) );
	}
}
