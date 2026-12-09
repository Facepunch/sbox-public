using Sandbox.Engine;
using Sandbox.UI.Construct;
using System.IO;

namespace Sandbox.UI;

/// <summary>
/// Registers a Panel as the preview for a resource type. Its public constructor takes
/// the resource to display. The most specific matching resource type is used.
/// </summary>
[AttributeUsage( AttributeTargets.Class, Inherited = false )]
public sealed class AssetPreviewForAttribute( Type resourceType ) : Attribute
{
	/// <summary>
	/// The resource type accepted by the panel's constructor.
	/// </summary>
	public Type ResourceType { get; } = resourceType;
}

/// <summary>
/// Displays a resource using a panel registered with AssetPreviewForAttribute.
/// The preview owns the child panel. The caller retains ownership of the resource.
/// </summary>
[StyleSheet.Inline( "assetpreview", ".assetpreview { flex-direction: column; min-width: 0; min-height: 0; } .assetpreview > .asset-name { flex-shrink: 0; padding: 5px 8px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; } .assetpreview > .asset-content { flex-grow: 1; min-height: 0; min-width: 0; } .assetpreview > .asset-message { align-items: center; justify-content: center; opacity: 0.65; }" )]
public sealed class AssetPreviewPanel : Panel
{
	readonly Label title;
	Panel content;

	/// <summary>
	/// Resource to display. Assign null to clear the preview.
	/// </summary>
	public Resource Asset
	{
		get;
		set
		{
			if ( ReferenceEquals( field, value ) ) return;
			field = value;
			Rebuild();
		}
	}

	/// <summary>
	/// Creates an empty preview.
	/// </summary>
	public AssetPreviewPanel()
	{
		AddClass( "assetpreview" );
		title = Add.Label( "", "asset-name" );
		Rebuild();
	}

	void Rebuild()
	{
		content?.Delete( true );
		title.Text = Path.GetFileName( Asset?.ResourcePath );
		title.Style.Display = string.IsNullOrEmpty( title.Text ) ? DisplayMode.None : DisplayMode.Flex;

		var handler = Asset.IsValid() && !Asset.IsError ? FindHandler( Asset.GetType() ) : null;
		if ( handler is null )
		{
			var message = Asset is null ? "No asset selected" : !Asset.IsValid() || Asset.IsError ? "Asset unavailable" : "No preview available";
			content = Add.Label( message, "asset-message" );
		}
		else
		{
			content = AddChild( handler.Create<Panel>( [Asset] ) );
		}
		content.AddClass( "asset-content" );
	}

	internal static TypeDescription FindHandler( Type resourceType )
	{
		var library = GlobalContext.Current.TypeLibrary;
		var local = library.GetTypesWithAttribute<AssetPreviewForAttribute>( false );
		var editor = Sandbox.Internal.TypeLibrary.Editor;
		var handlers = editor is null || editor == library ? local : local.Concat( editor.GetTypesWithAttribute<AssetPreviewForAttribute>( false ) );

		for ( var type = resourceType; type is not null && typeof( Resource ).IsAssignableFrom( type ); type = type.BaseType )
		{
			foreach ( var (panel, registration) in handlers )
			{
				if ( registration.ResourceType == type && !panel.TargetType.IsAbstract && typeof( Panel ).IsAssignableFrom( panel.TargetType ) )
					return panel;
			}
		}
		return null;
	}
}
