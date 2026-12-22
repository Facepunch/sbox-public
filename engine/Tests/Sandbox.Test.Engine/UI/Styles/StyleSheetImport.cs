using Sandbox.Engine;
using Sandbox.UI;
using System;

namespace UITests;

[TestClass]
[DoNotParallelize]
public class StyleSheetImportTest
{
	[TestMethod]
	public void NestedVariableParsingRestoresTheOuterMount()
	{
		var context = GlobalContext.Current;
		var previous = context.FileMount;
		var outer = new MemoryFileSystem();
		var inner = new MemoryFileSystem();
		try
		{
			context.FileMount = outer;
			outer.WriteAllText( "theme.scss", "$color: red;" );
			inner.WriteAllText( "theme.scss", "$color: blue;" );
			const string source = "@import 'theme.scss';";

			System.Collections.Generic.IEnumerable<(string, string)> Variables()
			{
				context.FileMount = inner;
				try
				{
					yield return ("$nested", StyleParser.ParseSheet( source ).GetVariable( "$color" ));
				}
				finally
				{
					context.FileMount = outer;
				}
			}

			using var batch = new StyleParser.SourceBatch();
			var sheet = StyleParser.ParseSheet( source, variables: Variables() );
			Assert.AreEqual( "blue", sheet.GetVariable( "$nested" ) );
			Assert.AreEqual( "red", sheet.GetVariable( "$color" ) );
		}
		finally
		{
			context.FileMount = previous;
			outer.Dispose();
			inner.Dispose();
		}
	}

	[TestMethod]
	public void NestedBatchesShareSourcesUntilTheOuterScopeUnwinds()
	{
		var context = GlobalContext.Current;
		var previous = context.FileMount;
		var files = new MemoryFileSystem();
		try
		{
			context.FileMount = files;
			files.WriteAllText( "theme.scss", "$color: red;" );
			static string Color() => StyleParser.ParseSheet( "@import 'theme.scss';" ).GetVariable( "$color" );

			void ParseBatch()
			{
				using var outer = new StyleParser.SourceBatch();
				using ( new StyleParser.SourceBatch() )
					Assert.AreEqual( "red", Color() );

				files.WriteAllText( "theme.scss", "$color: blue;" );
				Assert.AreEqual( "red", Color() );
				StyleParser.ParseSheet( "@import 'missing.scss';" );
			}

			var error = Assert.ThrowsException<Exception>( ParseBatch );
			StringAssert.Contains( error.Message, "Missing import" );
			Assert.AreEqual( "blue", Color() );
			using ( new StyleParser.SourceBatch() )
				Assert.AreEqual( "blue", Color() );
		}
		finally
		{
			context.FileMount = previous;
			files.Dispose();
		}
	}

	[TestMethod]
	public void ImportDepthIsLocalToEachSheet()
	{
		var context = GlobalContext.Current;
		var previous = context.FileMount;
		var files = new MemoryFileSystem();
		try
		{
			context.FileMount = files;
			files.WriteAllText( "loop.scss", "@import 'loop.scss';" );
			files.WriteAllText( "theme.scss", "$color: blue;" );

			using var batch = new StyleParser.SourceBatch();
			var error = Assert.ThrowsException<Exception>( () => StyleParser.ParseSheet( "@import 'loop.scss';" ) );
			StringAssert.Contains( error.Message, "Possible infinite @import loop" );
			Assert.AreEqual( "blue", StyleParser.ParseSheet( "@import 'theme.scss';" ).GetVariable( "$color" ) );
		}
		finally
		{
			context.FileMount = previous;
			files.Dispose();
		}
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void RecoveryKeepsMalformedImportsForHotload( bool batch )
	{
		var context = GlobalContext.Current;
		var previous = context.FileMount;
		var files = new MemoryFileSystem();
		try
		{
			context.FileMount = files;
			files.WriteAllText( "broken.scss", "/* unfinished" );
			static StyleSheet Parse() => StyleParser.ParseSheet( "@import 'broken.scss';", "main.scss", recover: true );
			void Check()
			{
				CollectionAssert.Contains( Parse().IncludedFiles, "/broken.scss" );
				files.WriteAllText( "broken.scss", "$fixed: green;" );
				Assert.AreEqual( "green", Parse().GetVariable( "$fixed" ) );
			}

			if ( batch )
			{
				using var scope = new StyleParser.SourceBatch();
				Check();
			}
			else Check();
		}
		finally
		{
			context.FileMount = previous;
			files.Dispose();
		}
	}

	[TestMethod]
	public void SharedImportsExpandPerSheetAndRefreshAcrossMountsAndTicks()
	{
		var context = GlobalContext.Current;
		var previous = context.FileMount;
		var mounted = new AggregateFileSystem();
		var files = new MemoryFileSystem();
		var replacement = new MemoryFileSystem();
		try
		{
			context.FileMount = mounted;
			mounted.Mount( files );
			files.WriteAllText( "theme.scss", "// header\n$result: /* local */ $color; // end" );
			replacement.WriteAllText( "theme.scss", "$result: blue;" );

			static StyleSheet Parse( string color ) => StyleParser.ParseSheet( $"$color: {color}; @import '/theme.scss';" );
			using ( new StyleParser.SourceBatch() )
			{
				var red = Parse( "red" );
				var green = Parse( "green" );
				Assert.AreEqual( "red", red.GetVariable( "$result" ) );
				Assert.AreEqual( "green", green.GetVariable( "$result" ) );
				CollectionAssert.AreEqual( red.IncludedFiles, green.IncludedFiles );
				mounted.UnMount( files );
				mounted.Mount( replacement );
				Assert.AreEqual( "blue", Parse( "red" ).GetVariable( "$result" ) );
			}

			replacement.WriteAllText( "theme.scss", "$result: black;" );
			using ( new StyleParser.SourceBatch() )
				Assert.AreEqual( "black", Parse( "red" ).GetVariable( "$result" ) );
		}
		finally
		{
			context.FileMount = previous;
			mounted.Dispose();
			files.Dispose();
			replacement.Dispose();
		}
	}

	[TestMethod]
	public void ImportsPreferLocalFilesAndFallBackOnlyWhenMissing()
	{
		var context = GlobalContext.Current;
		var previous = context.FileMount;
		var files = new MemoryFileSystem();
		try
		{
			context.FileMount = files;
			files.CreateDirectory( "ui" );
			files.WriteAllText( "ui/local.scss", "" );
			files.WriteAllText( "local.scss", "$wrong: red;" );
			files.WriteAllText( "shared.scss", "$shared: green;" );
			files.WriteAllText( "root.scss", "$root: blue;" );

			var sheet = StyleParser.ParseSheet( """@import "local.scss", "shared.scss", "/root.scss";""", "ui/main.scss" );
			Assert.IsNull( sheet.GetVariable( "$wrong" ) );
			Assert.AreEqual( "green", sheet.GetVariable( "$shared" ) );
			Assert.AreEqual( "blue", sheet.GetVariable( "$root" ) );
			Assert.ThrowsException<Exception>( () => StyleParser.ParseSheet( """@import "missing.scss";""", "ui/main.scss" ) );
		}
		finally
		{
			context.FileMount = previous;
			files.Dispose();
		}
	}

	[TestMethod]
	public void Parsing()
	{
		GlobalContext.Current.FileMount = new AggregateFileSystem();
		FileSystem.Mounted.Mount( new LocalFileSystem( Environment.CurrentDirectory ) );

		var sheet = StyleSheet.FromFile( "unittest/styles/import-test.scss" );

		Assert.IsNotNull( sheet );

		// Test variables
		Assert.AreEqual( sheet.GetVariable( "$primary" ), "red" );
		Assert.AreEqual( sheet.GetVariable( "$white" ), "black" );

		// A dropped import would silently skip its switch case below - assert each selector is present.
		Assert.IsTrue( sheet.Nodes.Any( n => n.SelectorStrings.Contains( ".one" ) ) );
		Assert.IsTrue( sheet.Nodes.Any( n => n.SelectorStrings.Contains( ".include" ) ) );

		// Test styles
		foreach ( var node in sheet.Nodes )
		{
			switch ( node.SelectorStrings.First() )
			{
				case ".one":
					{
						Assert.AreEqual( node.Styles.MarginTop.ToString(), "50px" );
						Assert.AreEqual( node.Styles.BackgroundColor.Value.Hex, "#FF0000" );
						break;
					}
				case ".include":
					{
						Assert.AreEqual( node.Styles.BackgroundColor.Value.Hex, "#FF0000" );
						break;
					}
			}
		}
	}

	[TestMethod]
	public void NestedImports()
	{
		GlobalContext.Current.FileMount = new AggregateFileSystem();
		FileSystem.Mounted.Mount( new LocalFileSystem( Environment.CurrentDirectory ) );

		var sheet = StyleSheet.FromFile( "unittest/styles/nested/nested-import-test.scss" );

		Assert.IsNotNull( sheet );

		// Test variables
		Assert.AreEqual( sheet.GetVariable( "$var1" ), "red" );
		Assert.AreEqual( sheet.GetVariable( "$var2" ), "blue" );
		Assert.AreEqual( sheet.GetVariable( "$var3" ), "pink" ); // Was green but overridden by the nested import

		// A dropped import would silently skip its switch case below - assert each selector is present.
		Assert.IsTrue( sheet.Nodes.Any( n => n.SelectorStrings.Contains( ".base" ) ) );
		Assert.IsTrue( sheet.Nodes.Any( n => n.SelectorStrings.Contains( ".nested" ) ) );

		// Test styles
		foreach ( var node in sheet.Nodes )
		{
			switch ( node.SelectorStrings.First() )
			{
				case ".base":
					{
						Assert.AreEqual( node.Styles.FontSize.ToString(), "32px" );
						Assert.AreEqual( node.Styles.FontColor?.Hex, "#0000FF" );
						break;
					}
				case ".nested":
					{
						Assert.AreEqual( node.Styles.FontSize.ToString(), "64px" );
						Assert.AreEqual( node.Styles.FontColor?.Hex, "#FF0000" );
						break;
					}
			}
		}
	}

	[TestMethod]
	public void ReloadingStyles()
	{
		GlobalContext.Current.FileMount = new AggregateFileSystem();
		FileSystem.Mounted.Mount( new LocalFileSystem( Environment.CurrentDirectory ) );

		var sheet = StyleSheet.FromString( ".box { background-color: red; }" );

		Assert.IsNotNull( sheet );
		Assert.AreEqual( sheet.Nodes.First().Styles.BackgroundColor, Color.Red );

		sheet.UpdateFromString( ".box { width: 100%; }" );

		Assert.AreEqual( sheet.Nodes.First().Styles.BackgroundColor, null );
	}

	/// <summary>
	/// Reset should only clear the current context's sheets.
	/// </summary>
	[TestMethod]
	public void ResetStyleSheetsIsContextScoped()
	{
		StyleSheet menuSheet;
		using ( GlobalContext.MenuScope() )
		{
			menuSheet = StyleSheet.FromFile( "unittest/a10-menu-only.scss", null, true );
		}

		var gameSheet = StyleSheet.FromFile( "unittest/a10-game-only.scss", null, true );
		StyleSheet.ResetStyleSheets();

		Assert.IsTrue( StyleSheet.AllLoaded.Contains( menuSheet ) );
		Assert.IsFalse( StyleSheet.AllLoaded.Contains( gameSheet ) );
	}

	[TestMethod]
	public void LoadedOnlyListsGameSheets()
	{
		StyleSheet menuSheet;
		using ( GlobalContext.MenuScope() )
		{
			menuSheet = StyleSheet.FromInline( ".menu-only { color: red; }", "inline:loaded-menu-only" );
		}

		Assert.IsFalse( StyleSheet.Loaded.Contains( menuSheet ) );

		using ( GlobalContext.MenuScope() )
		{
			Assert.IsFalse( StyleSheet.Loaded.Contains( menuSheet ) );
			StyleSheet.Loaded.Clear();
		}

		Assert.IsTrue( StyleSheet.AllLoaded.Contains( menuSheet ) );
	}

	/// <summary>
	/// Panels are built on several threads at once (this assembly runs tests in parallel). Loading sheets concurrently
	/// must neither corrupt the loaded list (a null slot made every later FromFile throw) nor load one key twice.
	/// </summary>
	[TestMethod]
	public void ConcurrentLoadsKeepTheLoadedListIntact()
	{
		const int keys = 64;
		var results = new StyleSheet[keys, 16];

		System.Threading.Tasks.Parallel.For( 0, keys * 16, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 16 }, i =>
		{
			// The ambient context flows into the parallel tasks, so every load is in this test's context
			results[i % keys, i / keys] = StyleSheet.FromInline( ".a { width: 1px; }", $"inline:concurrent-{i % keys}" );
		} );

		lock ( StyleSheet.AllLoaded )
		{
			Assert.IsFalse( StyleSheet.AllLoaded.Contains( null ) );
			for ( int k = 0; k < keys; k++ )
			{
				Assert.AreEqual( 1, StyleSheet.AllLoaded.Count( x => x.FileName == $"inline:concurrent-{k}" ) );
				for ( int n = 0; n < 16; n++ )
					Assert.AreSame( results[k, 0], results[k, n] );
			}

			StyleSheet.AllLoaded.RemoveAll( x => x?.FileName?.StartsWith( "inline:concurrent-" ) == true );
		}
	}
}
