using Sandbox.DataModel;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Sandbox.LauncherUI;

/// <summary>
/// New project screen - pick a template, name it, create it. The creation itself is the same as
/// the Qt creator's: copy the template with $ident/$title substitution, write the .sbproj.
/// </summary>
class ProjectCreatorPanel : Panel
{
	/// <summary>
	/// Done - with the new .sbproj path, or null if cancelled.
	/// </summary>
	public Action<string> OnDone { get; set; }

	record Template( string Path, ProjectConfig Config, string Icon, string Description, int Order );

	readonly List<Template> _templates = new();
	Template _selected;

	TextEntry _nameBox;
	Editor.FolderSelector _folderBox;
	Checkbox _createGitIgnore;
	Checkbox _setDefaultLocation;
	Label _description;
	Label _pathPreview;

	Button _createButton;

	public ProjectCreatorPanel()
	{
		AddClass( "creator" );

		var container = this.Add.Panel( "creator-container" );
		container.Add.Label( "New Project", "heading" );

		var body = container.Add.Panel( "creator-body" );

		var templates = body.Add.Panel( "template-pane" );
		templates.Add.Label( "Choose a starting point", "section-heading" );

		FindTemplates();
		BuildTemplateGrid( templates );

		var settings = body.Add.Panel( "settings" );
		settings.Add.Label( "Project details", "section-heading" );

		var nameField = Field( settings, "Title" );
		_nameBox = nameField.AddChild<TextEntry>();
		_nameBox.Placeholder = "My Project";
		_nameBox.OnTextEdited = _ => UpdatePathPreview();

		var folderField = Field( settings, "Location" );
		_folderBox = folderField.AddChild<Editor.FolderSelector>();
		_folderBox.Text = LauncherPreferences.DefaultProjectLocation;
		_folderBox.ValueChanged = _ => UpdatePathPreview();

		var otherField = Field( settings, "Other" );

		_createGitIgnore = otherField.AddChild<Checkbox>();
		_createGitIgnore.LabelText = "Create .gitignore";
		_createGitIgnore.Checked = true;

		_setDefaultLocation = otherField.AddChild<Checkbox>();
		_setDefaultLocation.LabelText = "Set as Default Project Location";

		var buttons = container.Add.Panel( "buttons" );

		buttons.AddChild( new Button( "Back", null, "flatbutton", () => OnDone?.Invoke( null ) ) );

		buttons.Add.Panel( "grow" );

		_pathPreview = buttons.Add.Label( "", "path-preview" );

		_createButton = buttons.AddChild( new Button( "Create", "add_box", "primarybutton", Create ) );

		UpdatePathPreview();
	}

	Panel Field( Panel parent, string title )
	{
		var field = parent.AddChild<Panel>();
		field.AddClass( "field" );
		field.Add.Label( title, "label" );
		return field;
	}

	internal void CheckSmokeTest()
	{
		if ( _templates.Count == 0 ) throw new Exception( "No project templates loaded." );
		foreach ( var template in _templates )
		{
			using var json = JsonDocument.Parse( template.Config.ToJson() );
			if ( json.RootElement.GetProperty( "Title" ).GetString() != template.Config.Title )
				throw new Exception( "Project template JSON did not round-trip." );
		}
		_nameBox.Text = "Smoke Test";
		UpdatePathPreview();
		if ( string.IsNullOrWhiteSpace( _pathPreview.Text ) ) throw new Exception( "No project path preview." );
	}

	/// <summary>
	/// The same template scan the Qt creator did - every folder in /templates with an
	/// $ident.sbproj in it. The ProjectTemplate meta block is what marks one as shown here,
	/// and carries its icon, description and sort order.
	/// </summary>
	void FindTemplates()
	{
		var root = DesktopApplication.Current.Root;

		if ( !root.DirectoryExists( "/templates" ) ) return;

		foreach ( var directory in root.FindDirectory( "/templates" ) )
		{
			var configPath = $"/templates/{directory}/$ident.sbproj";
			if ( !root.FileExists( configPath ) ) continue;

			try
			{
				var config = JsonSerializer.Deserialize( root.ReadAllText( configPath ), ProjectDataJson.Default.ProjectConfig );

				if ( !config.TryGetMeta( "ProjectTemplate", out JsonElement display ) ) continue;

				var icon = "question_mark";
				if ( display.TryGetProperty( "Icon", out var iconProperty ) )
					icon = iconProperty.GetString() ?? icon;

				var description = "No description provided.";
				if ( display.TryGetProperty( "Description", out var descriptionProperty ) )
					description = descriptionProperty.GetString() ?? description;

				var order = 0;
				if ( display.TryGetProperty( "Order", out var orderProperty ) && orderProperty.TryGetInt32( out var o ) )
					order = o;

				_templates.Add( new Template( root.GetFullPath( $"/templates/{directory}" ), config, icon, description, order ) );
			}
			catch
			{
				// A broken template doesn't take the creator down
			}
		}

		_templates.Sort( ( a, b ) => a.Order.CompareTo( b.Order ) );
	}

	void BuildTemplateGrid( Panel parent )
	{
		var grid = parent.AddChild<Panel>();
		grid.AddClass( "templates" );

		var cells = new Dictionary<Template, Panel>();

		foreach ( var template in _templates )
		{
			var current = template;

			var cell = grid.Add.Panel( "template" );
			cell.AddEventListener( "onclick", () =>
			{
				_selected = current;
				_description.Text = current.Description;

				foreach ( var (t, p) in cells )
					p.SetClass( "selected", t == current );
			} );

			cell.Add.Icon( current.Icon, "icon" );
			cell.Add.Label( current.Config.Title );

			cells[current] = cell;
		}

		_description = parent.Add.Label( "", "template-description" );

		_selected = _templates.FirstOrDefault();

		if ( _selected is not null && cells.TryGetValue( _selected, out var first ) )
		{
			first.SetClass( "selected", true );
			_description.Text = _selected.Description;
		}
	}

	string ProjectTitle => string.IsNullOrWhiteSpace( _nameBox.Text ) ? "My Project" : _nameBox.Text.Trim();

	string ProjectFolder => string.IsNullOrWhiteSpace( _folderBox.Text ) ? LauncherPreferences.DefaultProjectLocation : _folderBox.Text.Trim();

	string ProjectIdent
	{
		get
		{
			var ident = ProjectTemplateFiles.MakeIdent( ProjectTitle );
			return ident.Length == 0 ? "my_project" : ident;
		}
	}

	string ProjectPath => Path.Combine( ProjectFolder, ProjectIdent );

	/// <summary>
	/// The footer shows where the project will end up, and complains if it's already taken.
	/// </summary>
	void UpdatePathPreview()
	{
		var path = ProjectPath;
		var exists = Path.Exists( path );

		_pathPreview.Text = exists ? $"{path} already exists" : path;
		_pathPreview.SetClass( "error", exists );

		_createButton.Disabled = exists;
	}

	/// <summary>
	/// Make the project - the same steps as the Qt creator.
	/// </summary>
	void Create()
	{
		var projectPath = ProjectPath;

		if ( Path.Exists( projectPath ) )
		{
			UpdatePathPreview();
			return;
		}

		Directory.CreateDirectory( projectPath );

		var config = _selected.Config;
		config.Ident = ProjectIdent;
		config.Title = ProjectTitle;
		config.Org = "local";
		config.Type ??= "game";

		// clear out template info from our new project, it's not needed for end users
		config.SetMeta( "ProjectTemplate", null );

		if ( _selected is not null )
		{
			ProjectTemplateFiles.Copy( _selected.Path, projectPath, config.Ident, config.Title );
		}

		var configPath = Path.Combine( projectPath, $"{config.Ident}.sbproj" );
		File.WriteAllText( configPath, config.ToJson() );

		if ( _createGitIgnore.Checked && !File.Exists( Path.Combine( projectPath, ".gitignore" ) ) )
		{
			File.Copy( DesktopApplication.Current.Root.GetFullPath( "/templates/template.gitignore" ), Path.Combine( projectPath, ".gitignore" ) );
		}

		if ( _setDefaultLocation.Checked )
		{
			LauncherPreferences.DefaultProjectLocation = ProjectFolder;
		}

		OnDone?.Invoke( configPath );
	}
}
