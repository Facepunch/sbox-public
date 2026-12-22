#if PANEL_WIDGETS
using Editor;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class FileDialogTests : WidgetTest
{
	Func<FileDialog.Request, Task<string[]>> _show;
	Action<bool> _step;
	string _folder;

	[TestInitialize]
	public void SetUpDialogs()
	{
		_show = FileDialog.ShowDialog;
		_step = NestedLoop.Step;
		_folder = Directory.CreateTempSubdirectory( "filedialog" ).FullName;
	}

	[TestCleanup]
	public void TearDownDialogs()
	{
		FileDialog.ShowDialog = _show;
		NestedLoop.Step = _step;
		Directory.Delete( _folder, true );
	}

	static string Slashes( string path ) => path.Replace( '\\', '/' );

	FileDialog Dialog() => Window( new FileDialog( null ) { Directory = _folder } );

	[TestMethod]
	[DataRow( "Sound File (*.sound)", "Sound File (*.sound)|sound" )]
	[DataRow( "(*.scene; *.prefab)", "(*.scene; *.prefab)|scene;prefab" )]
	[DataRow( "Image (*.png *.jpg *.jpeg)", "Image (*.png *.jpg *.jpeg)|png;jpg;jpeg" )]
	[DataRow( "Binary FBX (*.fbx);;Wavefront OBJ (*.obj)", "Binary FBX (*.fbx)|fbx|Wavefront OBJ (*.obj)|obj" )]
	[DataRow( "*.webm *.mp4", "*.webm *.mp4|webm;mp4" )]
	[DataRow( "Styles (*.razor.scss)", "Styles (*.razor.scss)|razor.scss" )]
	[DataRow( "Everything (*)", "Everything (*)|*" )]
	[DataRow( "Everything (*.*)", "Everything (*.*)|*" )]
	[DataRow( "Some (a*.png)", "Some (a*.png)|*" )]
	[DataRow( "", null )]
	[DataRow( null, null )]
	public void NameFilters( string filter, string expected ) => Assert.AreEqual( expected, FileDialog.ParseNameFilter( filter ) );

	[TestMethod]
	public void SavesWithTheSuffix()
	{
		FileDialog.Request asked = default;
		FileDialog.ShowDialog = request =>
		{
			asked = request;
			return Task.FromResult( new[] { Path.Combine( _folder, "typed" ) } );
		};

		var dialog = Dialog();
		dialog.Title = "Save it";
		dialog.DefaultSuffix = ".sound";
		dialog.SelectFile( "untitled.sound" );
		dialog.SetFindFile();
		dialog.SetModeSave();
		dialog.SetNameFilter( "Sound File (*.sound)" );

		Assert.IsTrue( dialog.Execute() );
		Assert.IsTrue( asked.Save );
		Assert.AreEqual( "Save it", asked.Title );
		Assert.AreEqual( Path.Combine( _folder, "untitled.sound" ), asked.Path );
		Assert.AreEqual( "sound", dialog.DefaultSuffix );
		Assert.AreEqual( Slashes( Path.Combine( _folder, "typed.sound" ) ), dialog.SelectedFile );
		Assert.AreEqual( Slashes( _folder ), dialog.Directory );
	}

	[TestMethod]
	[DataRow( "a.b", "Prefab (*.prefab)", "a.b.prefab" )]
	[DataRow( "a.PREFAB", "Prefab (*.prefab)", "a.PREFAB" )]
	[DataRow( "a.obj", "FBX (*.fbx);;OBJ (*.obj)", "a.obj" )]
	[DataRow( "a.txt", null, "a.txt" )]
	[DataRow( "a", null, "a.prefab" )]
	public void SuffixOnlyWhereItsMissing( string typed, string filter, string expected )
	{
		FileDialog.ShowDialog = _ => Task.FromResult( new[] { Path.Combine( _folder, typed ) } );

		var dialog = Dialog();
		dialog.DefaultSuffix = "prefab";
		dialog.SetModeSave();
		dialog.SetNameFilter( filter );

		Assert.IsTrue( dialog.Execute() );
		Assert.AreEqual( expected, Path.GetFileName( dialog.SelectedFile ) );
	}

	/// <summary>
	/// The system asks about replacing what was typed. If the suffix makes it another file, that has to be asked about too.
	/// </summary>
	[TestMethod]
	public void NeverReplacesAFileUnasked()
	{
		var existing = Path.Combine( _folder, "typed.prefab" );
		File.WriteAllText( existing, "" );

		var asked = new List<string>();
		FileDialog.ShowDialog = request =>
		{
			asked.Add( request.Path );
			return Task.FromResult( new[] { asked.Count == 1 ? Path.Combine( _folder, "typed" ) : request.Path } );
		};

		var dialog = Dialog();
		dialog.DefaultSuffix = "prefab";
		dialog.SetModeSave();

		Assert.IsTrue( dialog.Execute() );
		Assert.AreEqual( 2, asked.Count );
		Assert.AreEqual( existing, asked[1] );
		Assert.AreEqual( Slashes( existing ), dialog.SelectedFile );
	}

	[TestMethod]
	public void WaitsForAnAnswer()
	{
		var answer = new TaskCompletionSource<string[]>();
		FileDialog.ShowDialog = _ => answer.Task;

		var steps = 0;
		NestedLoop.Step = input =>
		{
			Assert.IsFalse( input, "The rest of the editor can't be used meanwhile" );
			if ( ++steps == 3 ) answer.SetResult( [Path.Combine( _folder, "a.fbx" ), Path.Combine( _folder, "b.fbx" )] );
		};

		var dialog = Dialog();
		dialog.SetFindExistingFiles();
		dialog.SetModeOpen();

		Assert.IsTrue( dialog.Execute() );
		Assert.AreEqual( 3, steps );
		CollectionAssert.AreEqual( new[] { Slashes( Path.Combine( _folder, "a.fbx" ) ), Slashes( Path.Combine( _folder, "b.fbx" ) ) }, dialog.SelectedFiles );
	}

	[TestMethod]
	public void FoldersStartInside()
	{
		FileDialog.Request asked = default;
		FileDialog.ShowDialog = request => { asked = request; return Task.FromResult<string[]>( null ); };

		var dialog = Dialog();
		dialog.SetFindDirectory();

		Assert.IsFalse( dialog.Execute() );
		Assert.AreEqual( _folder + Path.DirectorySeparatorChar, asked.Path );
		Assert.IsNull( asked.Title );
	}
}
#endif
