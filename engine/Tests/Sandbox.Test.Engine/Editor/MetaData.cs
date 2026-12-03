using System.IO;

namespace EditorTests;

[TestClass]
public partial class MetaDataTest
{
	/// <summary>
	/// File shouldn't get created on pure read
	/// </summary>
	[TestMethod]
	public void NoFileCreateOnRead()
	{
		var fn = Path.Combine( System.Environment.CurrentDirectory, "output_file.json" );
		var md = new Editor.MetaData( fn );

		Assert.IsNull( md.Get<string>( "My Key Name", null ) );
		Assert.AreEqual( md.Get( "My Key Name", "missing" ), "missing" );

		Assert.IsNotNull( md );
		Assert.IsFalse( System.IO.File.Exists( fn ) );
	}

	/// <summary>
	/// Can we read values from an existing file?
	/// </summary>
	[TestMethod]
	public void Reading()
	{
		var fn = Path.Combine( System.Environment.CurrentDirectory, "unittest/metadata_read_test.json" );
		Assert.IsTrue( System.IO.File.Exists( fn ) );

		var md = new Editor.MetaData( fn );
		Assert.IsNotNull( md );

		Assert.IsTrue( md.GetElement( "string_value" ).HasValue );

		Assert.AreEqual( "string!", md.Get( "string_value", "missing" ) );

		Assert.AreEqual( 567, md.Get<int>( "int_value" ) );
		Assert.AreEqual( 567, md.Get<long>( "int_value" ) );
		Assert.AreEqual( 567ul, md.Get<ulong>( "int_value" ) );
		Assert.AreEqual( 567u, md.Get<uint>( "int_value" ) );
		Assert.AreEqual( 567, md.GetInt( "int_value", 0 ) );

		Assert.AreEqual( 567.89f, md.Get<float>( "float_value" ) );
		Assert.AreEqual( 567.89, md.Get<double>( "float_value" ) );
		Assert.AreEqual( 567.89f, md.GetFloat( "float_value", 0 ) );

		var intArray = md.Get<int[]>( "int_array" );
		Assert.AreEqual( 2, intArray[0] );
		Assert.AreEqual( 3, intArray[1] );
		Assert.AreEqual( 4, intArray[2] );
		Assert.AreEqual( 5, intArray[3] );
		Assert.AreEqual( 6, intArray[4] );

	}

	/// <summary>
	/// Can we write to a file without it getting corrupted?
	/// </summary>
	[TestMethod]
	public void Writing()
	{
		var fn = Path.Combine( System.Environment.CurrentDirectory, ".source2", "meta_written.json" );

		if ( System.IO.File.Exists( fn ) )
			System.IO.File.Delete( fn );

		Assert.IsFalse( System.IO.File.Exists( fn ) );

		// First write
		{
			var md = new Editor.MetaData( fn );

			md.Set( "Hello", "Hello Sir" );
			md.Set( "PersistantValue", "Still Here" );
		}

		// Make sure it wrote properly
		{
			var md = new Editor.MetaData( fn );

			Assert.AreEqual( "Hello Sir", md.GetString( "Hello" ) );
			Assert.AreEqual( "Still Here", md.GetString( "PersistantValue" ) );
		}

		// Overwrite, and add
		{
			var md = new Editor.MetaData( fn );

			md.Set( "Hello", 345 );
			md.Set( "Two", 678 );

			Assert.AreEqual( "Still Here", md.GetString( "PersistantValue" ) );
		}

		// Make sure it wrote properly
		{
			var md = new Editor.MetaData( fn );

			Assert.AreEqual( null, md.GetString( "Hello" ) );
			Assert.AreEqual( 345, md.GetInt( "Hello" ) );
			Assert.AreEqual( "Still Here", md.GetString( "PersistantValue" ) );
		}

		Assert.IsTrue( System.IO.File.Exists( fn ) );
	}

	/// <summary>
	/// Does it all break down when reading and writing values to an already large file?
	/// </summary>
	[TestMethod]
	public void ReadWriteLargeFile()
	{
		// Don't mutate the git-tracked fixture - copy it into .source2 and work on the copy
		var source = Path.Combine( System.Environment.CurrentDirectory, "unittest/metadata_large.json" );
		Assert.IsTrue( System.IO.File.Exists( source ) );

		var fn = Path.Combine( System.Environment.CurrentDirectory, ".source2", "meta_large.json" );
		System.IO.Directory.CreateDirectory( Path.GetDirectoryName( fn ) );
		System.IO.File.Copy( source, fn, true );

		Assert.IsTrue( System.IO.File.Exists( fn ) );

		// First write
		{
			var md = new Editor.MetaData( fn );

			md.Set( "Hello", "Hello Sir" );
			md.Set( "PersistantValue", "Still Here" );
		}

		// Make sure it wrote properly
		{
			var md = new Editor.MetaData( fn );

			Assert.AreEqual( "Hello Sir", md.GetString( "Hello" ) );
			Assert.AreEqual( "Still Here", md.GetString( "PersistantValue" ) );
		}

		// Overwrite, and add
		{
			var md = new Editor.MetaData( fn );

			md.Set( "Hello", 345 );
			md.Set( "Two", 678 );

			Assert.AreEqual( "Still Here", md.GetString( "PersistantValue" ) );
		}

		// Make sure it wrote properly
		{
			var md = new Editor.MetaData( fn );

			Assert.AreEqual( null, md.GetString( "Hello" ) );
			Assert.AreEqual( 345, md.GetInt( "Hello" ) );
			Assert.AreEqual( "Still Here", md.GetString( "PersistantValue" ) );
		}

		Assert.IsTrue( System.IO.File.Exists( fn ) );
	}

	static string CreateTempMetaPath( string name )
	{
		var fn = Path.Combine( System.Environment.CurrentDirectory, ".source2", name );
		System.IO.Directory.CreateDirectory( Path.GetDirectoryName( fn ) );

		if ( System.IO.File.Exists( fn ) )
			System.IO.File.Delete( fn );

		return fn;
	}

	/// <summary>
	/// Write the file from outside of MetaData, bumping the write time so the change is always visible
	/// </summary>
	static void WriteExternally( string fn, string json )
	{
		var previous = System.IO.File.Exists( fn ) ? System.IO.File.GetLastWriteTimeUtc( fn ) : System.DateTime.UtcNow;

		System.IO.File.WriteAllText( fn, json );
		System.IO.File.SetLastWriteTimeUtc( fn, previous.AddSeconds( 10 ) );
	}

	/// <summary>
	/// A Set on the same instance is visible to the next Get, even though reads are cached
	/// </summary>
	[TestMethod]
	public void SetThenGetSameInstance()
	{
		var fn = CreateTempMetaPath( "meta_cache_set.json" );
		var md = new Editor.MetaData( fn );

		Assert.AreEqual( "missing", md.Get( "Value", "missing" ) );

		md.Set( "Value", "one" );
		Assert.AreEqual( "one", md.GetString( "Value" ) );

		// same length as before
		md.Set( "Value", "two" );
		Assert.AreEqual( "two", md.GetString( "Value" ) );

		md.Set<string>( "Value", null );
		Assert.AreEqual( "missing", md.Get( "Value", "missing" ) );
	}

	/// <summary>
	/// Changes made to the file by something else are picked up
	/// </summary>
	[TestMethod]
	public void ExternalChangeIsRead()
	{
		var fn = CreateTempMetaPath( "meta_cache_external.json" );
		WriteExternally( fn, """{ "Value": "one" }""" );

		var md = new Editor.MetaData( fn );
		Assert.AreEqual( "one", md.GetString( "Value" ) );

		// same length, only the write time tells them apart
		WriteExternally( fn, """{ "Value": "two" }""" );
		Assert.AreEqual( "two", md.GetString( "Value" ) );

		// a different MetaData instance writing to the same file
		new Editor.MetaData( fn ).Set( "Value", "three" );
		Assert.AreEqual( "three", md.GetString( "Value" ) );
	}

	/// <summary>
	/// Deleting the file and creating it again is picked up
	/// </summary>
	[TestMethod]
	public void DeleteAndRecreateIsRead()
	{
		var fn = CreateTempMetaPath( "meta_cache_delete.json" );
		WriteExternally( fn, """{ "Value": "one" }""" );

		var md = new Editor.MetaData( fn );
		Assert.AreEqual( "one", md.GetString( "Value" ) );

		System.IO.File.Delete( fn );
		Assert.IsNull( md.GetString( "Value" ) );

		WriteExternally( fn, """{ "Value": "two" }""" );
		Assert.AreEqual( "two", md.GetString( "Value" ) );
	}

	/// <summary>
	/// A broken file reads as empty, and reads properly again once it's fixed
	/// </summary>
	[TestMethod]
	public void InvalidJsonThenFixed()
	{
		var fn = CreateTempMetaPath( "meta_cache_invalid.json" );
		WriteExternally( fn, """{ "Value": "one" """ );

		var md = new Editor.MetaData( fn );
		Assert.AreEqual( "missing", md.Get( "Value", "missing" ) );
		Assert.AreEqual( "missing", md.Get( "Value", "missing" ) );

		WriteExternally( fn, """{ "Value": "one" }""" );
		Assert.AreEqual( "one", md.GetString( "Value" ) );
	}

	/// <summary>
	/// A file with a byte order mark, comments and trailing commas reads, and a Set keeps its other values
	/// </summary>
	[TestMethod]
	public void BomCommentsAndTrailingCommas()
	{
		var fn = CreateTempMetaPath( "meta_bom.json" );
		System.IO.File.WriteAllText( fn, "{\n  // a comment\n  \"Value\": \"one\",\n  \"List\": [ 1, 2 ],\n}", new System.Text.UTF8Encoding( true ) );

		var md = new Editor.MetaData( fn );
		Assert.AreEqual( "one", md.GetString( "Value" ) );
		CollectionAssert.AreEqual( new[] { 1, 2 }, md.Get<int[]>( "List" ) );
		Assert.IsTrue( md.TryGet<int[]>( "List", out var list ) );
		Assert.AreEqual( 2, list.Length );

		md.Set( "Other", 3 );
		Assert.AreEqual( "one", md.GetString( "Value" ) );
		Assert.AreEqual( 3, md.GetInt( "Other" ) );
		CollectionAssert.AreEqual( new[] { 1, 2 }, md.Get<int[]>( "List" ) );
	}

	/// <summary>
	/// An element from GetElement stays readable after the file is read and changed again: it isn't tied to a parse that's gone
	/// </summary>
	[TestMethod]
	public void ElementOutlivesLaterReads()
	{
		var fn = CreateTempMetaPath( "meta_element.json" );
		WriteExternally( fn, """{ "Value": { "Inner": [ "a", "b" ] } }""" );

		var md = new Editor.MetaData( fn );
		var element = md.GetElement( "Value" ).Value;

		for ( var i = 0; i < 10; i++ ) Assert.IsNotNull( md.GetElement( "Value" ) );
		md.Set( "Value", 5 );
		Assert.AreEqual( 5, md.GetInt( "Value" ) );

		Assert.AreEqual( "b", element.GetProperty( "Inner" )[1].GetString() );
	}

	/// <summary>
	/// A root that isn't an object reads as empty, and isn't written over by a Set
	/// </summary>
	[TestMethod]
	public void NonObjectRootIsKept()
	{
		var fn = CreateTempMetaPath( "meta_array.json" );
		WriteExternally( fn, """[ 1, 2 ]""" );

		var md = new Editor.MetaData( fn );
		Assert.IsNull( md.GetElement( "Value" ) );
		Assert.AreEqual( "missing", md.Get( "Value", "missing" ) );
		Assert.ThrowsException<System.InvalidOperationException>( () => md.Set( "Value", 1 ) );
		Assert.AreEqual( "[ 1, 2 ]", System.IO.File.ReadAllText( fn ) );
	}

	/// <summary>
	/// Every top level value of the .meta files shipped in core reads the same as a direct parse of the file
	/// </summary>
	[TestMethod]
	public void ShippedMetaFilesReadTheSame()
	{
		var files = System.IO.Directory.GetFiles( Path.Combine( System.Environment.CurrentDirectory, "core" ), "*.meta", SearchOption.AllDirectories );
		Assert.IsTrue( files.Length > 100 );

		var options = new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip };
		var values = 0;
		foreach ( var file in files )
		{
			using var document = System.Text.Json.JsonDocument.Parse( System.IO.File.ReadAllText( file ), options );
			if ( document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ) continue;

			var md = new Editor.MetaData( file );
			foreach ( var property in document.RootElement.EnumerateObject() )
			{
				Assert.AreEqual( property.Value.GetRawText(), md.GetElement( property.Name )?.GetRawText(), $"{file}: {property.Name}" );
				if ( property.Value.ValueKind == System.Text.Json.JsonValueKind.String )
					Assert.AreEqual( property.Value.GetString(), md.GetString( property.Name ), $"{file}: {property.Name}" );
				values++;
			}
		}

		Assert.IsTrue( values >= files.Length );
	}
}
