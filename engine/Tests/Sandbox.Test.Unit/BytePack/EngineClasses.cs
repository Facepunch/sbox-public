using Sandbox.DataModel;
using Sandbox.Internal;
using Sandbox.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace BytePackTests;

[Library]
public class ExposedEngineClass
{
	public static int Constructed;

	public ExposedEngineClass() => Constructed++;

	public string Url { get; set; }
}

[Library]
public class ClassWithPrivateSetter
{
	public string Secret { get; private set; }

	public void SetSecret( string value ) => Secret = value;
}

[Library, BytePack.Constructible]
public class ConstructibleWithPrivateSetter
{
	public string Name { get; set; }
	public string Secret { get; private set; }

	public void SetSecret( string value ) => Secret = value;
}

[Library]
public class GameHolder
{
	public GameSetting.Option Option { get; set; }
	public List<GameSetting.Option> OptionList { get; set; }
	public GameSetting.Option[] OptionArray { get; set; }
	public object Anything { get; set; }
}

// A peer names any type identity it likes, and building a class runs its constructor and setters
[TestClass, DoNotParallelize]
public class EngineClassesTest
{
	static TypeLibrary Library( bool game, params Type[] types )
	{
		var library = new TypeLibrary();
		foreach ( var assembly in types.Select( x => x.Assembly ).Distinct() )
			library.AddAssembly( assembly, game );
		return library;
	}

	static TypeLibrary GameAndEngine()
	{
		var library = Library( true, typeof( GameHolder ) );
		library.AddAssembly( typeof( GameSetting ).Assembly, false );
		return library;
	}

	static GameSetting.Option Option() => new() { Value = "big", Title = "Big", Icon = "zoom_in" };

	static void AssertOption( GameSetting.Option read )
	{
		Assert.AreEqual( "big", read?.Value );
		Assert.AreEqual( "Big", read.Title );
		Assert.AreEqual( "zoom_in", read.Icon );
	}

	static void AssertOptions( IEnumerable<GameSetting.Option> read )
	{
		Assert.AreEqual( 2, read?.Count() );
		foreach ( var option in read )
			AssertOption( option );
	}

	static int Id( TypeLibrary library, Type type ) => library.GetType( type ).Identity;

	static byte[] Bytes( params object[] parts )
	{
		var bs = ByteStream.Create( 64 );

		try
		{
			foreach ( var part in parts )
			{
				switch ( part )
				{
					case BytePack.Identifier identifier: bs.Write( identifier ); break;
					case int value: bs.Write( value ); break;
					case byte value: bs.Write( value ); break;
				}
			}

			return bs.ToArray();
		}
		finally
		{
			bs.Dispose();
		}
	}

	static void InvokeRpc( TypeLibrary library, string method, byte[] bytes )
	{
		var bs = ByteStream.CreateReader( bytes );

		try
		{
			RpcInvoker.Get( typeof( EngineClassesTest ).GetMethod( method, BindingFlags.NonPublic | BindingFlags.Static ) ).Invoke( null, library, ref bs );
		}
		finally
		{
			bs.Dispose();
		}
	}

	static object Received;
	static void ReceiveOption( GameSetting.Option option ) => Received = option;
	static void ReceiveOptionList( List<GameSetting.Option> options ) => Received = options;
	static void ReceiveOptionArray( GameSetting.Option[] options ) => Received = options;

	[TestMethod]
	public void EngineClassesWrite()
	{
		var engine = Library( false, typeof( GameSetting ) );

		Assert.IsNotNull( engine.ToBytes( Option() ) );
		Assert.IsNotNull( Library( false, typeof( ExposedEngineClass ) ).ToBytes( new ExposedEngineClass() ) );
	}

	[TestMethod]
	public void EngineClassesReadAsTheDeclaredType()
	{
		var engine = Library( false, typeof( GameSetting ) );

		AssertOption( engine.FromBytes<GameSetting.Option>( engine.ToBytes( Option() ) ) );
	}

	[TestMethod]
	public void EngineClassesReadAsAnRpcArgument()
	{
		var engine = Library( false, typeof( GameSetting ) );
		Received = null;

		InvokeRpc( engine, nameof( ReceiveOption ), engine.ToBytes( Option() ) );

		AssertOption( Received as GameSetting.Option );
	}

	[TestMethod]
	public void EngineClassesReadAsAGamePropertyType()
	{
		var library = GameAndEngine();

		var read = library.FromBytes<object>( library.ToBytes( new GameHolder { Option = Option() } ) ) as GameHolder;

		AssertOption( read?.Option );
	}

	[TestMethod]
	public void EngineClassesAreNotReadAsObject()
	{
		var engine = Library( false, typeof( GameSetting ) );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<object>( engine.ToBytes( Option() ) ) );

		var library = GameAndEngine();
		Assert.ThrowsException<InvalidDataException>( () => library.FromBytes<object>( library.ToBytes( new GameHolder { Anything = Option() } ) ) );
	}

	[TestMethod]
	public void EngineClassesAreNotBuiltFromBytes()
	{
		var bytes = Library( true, typeof( ExposedEngineClass ) ).ToBytes( new ExposedEngineClass { Url = "https://example.com" } );
		var engine = Library( false, typeof( ExposedEngineClass ) );

		ExposedEngineClass.Constructed = 0;
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<object>( bytes ) );
		Assert.AreEqual( 0, ExposedEngineClass.Constructed );

		Assert.AreEqual( "https://example.com", engine.FromBytes<ExposedEngineClass>( bytes )?.Url );
	}

	[TestMethod]
	public void WebPanelIsNotReadAsObjectOrPanel()
	{
		var engine = Library( false, typeof( WebPanel ) );
		var bytes = Bytes( BytePack.Identifier.Runtime, Id( engine, typeof( WebPanel ) ) );

		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<object>( bytes ) );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<Panel>( bytes ) );
	}

	[TestMethod]
	public void EngineClassCollectionsReadAsTheDeclaredType()
	{
		var engine = Library( false, typeof( GameSetting ) );

		AssertOptions( engine.FromBytes<List<GameSetting.Option>>( engine.ToBytes( new List<GameSetting.Option> { Option(), Option() } ) ) );
		AssertOptions( engine.FromBytes<GameSetting.Option[]>( engine.ToBytes( new[] { Option(), Option() } ) ) );
		AssertOptions( engine.FromBytes<Dictionary<string, GameSetting.Option>>( engine.ToBytes( new Dictionary<string, GameSetting.Option> { ["a"] = Option(), ["b"] = Option() } ) ).Values );
	}

	[TestMethod]
	public void EngineClassCollectionsReadAsRpcArguments()
	{
		var engine = Library( false, typeof( GameSetting ) );

		Received = null;
		InvokeRpc( engine, nameof( ReceiveOptionList ), engine.ToBytes( new List<GameSetting.Option> { Option(), Option() } ) );
		AssertOptions( Received as List<GameSetting.Option> );

		Received = null;
		InvokeRpc( engine, nameof( ReceiveOptionArray ), engine.ToBytes( new[] { Option(), Option() } ) );
		AssertOptions( Received as GameSetting.Option[] );
	}

	[TestMethod]
	public void EngineClassCollectionsReadAsGamePropertyTypes()
	{
		var library = GameAndEngine();
		var holder = new GameHolder { OptionList = [Option(), Option()], OptionArray = [Option(), Option()] };

		var read = library.FromBytes<object>( library.ToBytes( new List<GameHolder> { holder } ) ) as List<GameHolder>;

		AssertOptions( read?[0].OptionList );
		AssertOptions( read[0].OptionArray );
	}

	[TestMethod]
	public void EngineClassCollectionsAreNotReadAsObject()
	{
		var engine = Library( false, typeof( GameSetting ) );

		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<object>( engine.ToBytes( new List<GameSetting.Option> { Option() } ) ) );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<object>( engine.ToBytes( new[] { Option() } ) ) );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<List<object>>( engine.ToBytes( new List<object> { Option() } ) ) );
	}

	// A dictionary's values have no header of their own, the packer named once up front reads them all
	[TestMethod]
	public void EngineClassDictionaryValuesAreNotBuiltAsObject()
	{
		var engine = Library( false, typeof( ExposedEngineClass ) );
		var bytes = engine.ToBytes( new Dictionary<int, ExposedEngineClass> { [1] = new() { Url = "https://example.com" } } );

		ExposedEngineClass.Constructed = 0;
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<object>( bytes ) );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<Dictionary<int, object>>( bytes ) );
		Assert.AreEqual( 0, ExposedEngineClass.Constructed );

		Assert.AreEqual( "https://example.com", engine.FromBytes<Dictionary<int, ExposedEngineClass>>( bytes )?[1].Url );
	}

	[TestMethod]
	public void WebPanelIsNotReadFromACollection()
	{
		var engine = Library( false, typeof( WebPanel ) );
		var webPanel = Id( engine, typeof( WebPanel ) );

		var objectList = Bytes( BytePack.Identifier.List, 1, (byte)1, BytePack.Identifier.Runtime, webPanel );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<object>( objectList ) );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<List<object>>( objectList ) );

		var panelList = Bytes( BytePack.Identifier.List, 1, (byte)2, BytePack.Identifier.Runtime, Id( engine, typeof( Panel ) ), BytePack.Identifier.Runtime, webPanel );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<List<Panel>>( panelList ) );

		var panelArray = Bytes( BytePack.Identifier.Array, 1, (byte)2, BytePack.Identifier.Runtime, Id( engine, typeof( Panel ) ), BytePack.Identifier.Runtime, webPanel );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<Panel[]>( panelArray ) );

		var panelDictionary = Bytes( BytePack.Identifier.Dictionary, 1, BytePack.Identifier.Int, BytePack.Identifier.Runtime, webPanel, 1 );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<object>( panelDictionary ) );
		Assert.ThrowsException<InvalidDataException>( () => engine.FromBytes<Dictionary<int, Panel>>( panelDictionary ) );
	}

	[TestMethod]
	public void GameClassesStillRoundTrip()
	{
		var game = Library( true, typeof( ExposedEngineClass ) );

		var read = game.FromBytes<object>( game.ToBytes( new ExposedEngineClass { Url = "https://example.com" } ) );

		Assert.AreEqual( "https://example.com", (read as ExposedEngineClass)?.Url );
	}

	// A game's own setters are its code, so they keep round-tripping
	[TestMethod]
	public void GamePrivateSettersRoundTrip()
	{
		var game = Library( true, typeof( ClassWithPrivateSetter ) );
		var value = new ClassWithPrivateSetter();
		value.SetSecret( "from a peer" );

		var read = game.FromBytes<object>( game.ToBytes( value ) ) as ClassWithPrivateSetter;

		Assert.AreEqual( "from a peer", read?.Secret );
	}

	[TestMethod]
	public void EnginePrivateSettersAreNotRun()
	{
		var engine = Library( false, typeof( ConstructibleWithPrivateSetter ) );
		var value = new ConstructibleWithPrivateSetter { Name = "public" };
		value.SetSecret( "from a peer" );

		var read = engine.FromBytes<object>( engine.ToBytes( value ) ) as ConstructibleWithPrivateSetter;

		Assert.AreEqual( "public", read?.Name );
		Assert.IsNull( read.Secret );

		var declared = new ClassWithPrivateSetter();
		declared.SetSecret( "from a peer" );

		var readDeclared = engine.FromBytes<ClassWithPrivateSetter>( engine.ToBytes( declared ) );

		Assert.IsNotNull( readDeclared );
		Assert.IsNull( readDeclared.Secret );
	}

	[TestMethod]
	public void DamageInfoStillRoundTrips()
	{
		var engine = Library( false, typeof( DamageInfo ) );

		var read = engine.FromBytes<object>( engine.ToBytes( new DamageInfo { Damage = 12, Position = new Vector3( 1, 2, 3 ) } ) ) as DamageInfo;

		Assert.AreEqual( 12f, read?.Damage );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), read.Position );
	}
}
