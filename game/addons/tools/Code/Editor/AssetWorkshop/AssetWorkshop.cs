using Sandbox.UI;
using Sandbox.UI.Construct;
using System.Threading;
using Item = Sandbox.Storage.QueryItem;
using Order = Sandbox.Storage.SortOrder;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;

namespace Editor;

/// <summary>
/// Browses Steam asset packs while independent installer windows review project changes.
/// </summary>
public sealed partial class AssetWorkshop : Panel
{
	readonly PanelWindow window;
	readonly VirtualGrid grid;
	readonly Panel details;
	readonly PanelButton browse;
	readonly PanelButton subscriptions;
	readonly PanelButton assetPacksButton;
	readonly PanelButton editorPacksButton;
	readonly Sandbox.UI.TextEntry searchEntry;
	readonly Panel orders;
	readonly Panel browser;
	Vector2 returnOffset;
	PanelButton returnCard;
	readonly Panel feedback;
	readonly PanelLabel status;
	readonly PanelButton retry;
	readonly List<Item> items = new();
	readonly HashSet<ulong> ids = new();
	CancellationTokenSource request;
	Func<CancellationToken, Task<Storage.QueryResult>> next;
	readonly HashSet<string> cursors = new();
	AssetPackKind packKind;
	bool subscribed;
	bool loading;
	Item selected;
	PanelButton subscriptionAction;
	PanelLabel selectedAuthor;
	string search = "";
	Order sort = Order.RankedByVote;

	static string TitleFor( AssetPackKind kind ) => kind == AssetPackKind.EditorPack ? "Editor Workshop" : "Asset Workshop";
	string RequiredTag => packKind == AssetPackKind.EditorPack ? "editorpack" : "assetpack";
	string PackPlural => packKind == AssetPackKind.EditorPack ? "editor packs" : "asset packs";

	/// <summary>
	/// Opens the Asset Workshop (or Editor Workshop) or focuses its existing browser.
	/// </summary>
	public static AssetWorkshop Open( AssetPackKind kind = AssetPackKind.AssetPack )
	{
		var existing = PanelWindow.All.SelectMany( w => w.Root.Children ).OfType<AssetWorkshop>().FirstOrDefault();
		if ( existing is not null )
		{
			existing.SetPackKind( kind );
			existing.window.Focus();
			return existing;
		}

		var window = new PanelWindow( TitleFor( kind ), new Vector2( 960, 625 ) ) { MinSize = new( 650, 400 ), Resizable = true };
		var workshop = new AssetWorkshop( window, kind ) { Parent = window.Root };
		window.MoveToCenter();
		window.Focus();
		workshop.Reset();
		return workshop;
	}

	AssetWorkshop( PanelWindow window, AssetPackKind kind )
	{
		this.window = window;
		packKind = kind;
		StyleSheet.Load( "/styles/assetworkshop.scss" );
		AddClass( "editor-window asset-workshop" );

		browser = Add.Panel( "catalog-browser" );
		var sidebar = browser.Add.Panel( "sidebar" );
		var navigation = sidebar.Add.Panel( "navigation" );
		browse = navigation.AddChild( new PanelButton( "Browse", "grid_view", "navitem", () => ChangeSource( false ) ) );
		subscriptions = navigation.AddChild( new PanelButton( "Subscribed", "bookmarks", "navitem", () => ChangeSource( true ) ) );
		navigation.Add.Panel( "sectionlabel" ).Add.Label( "Sort by", "text" );
		orders = navigation.Add.Panel( "orders" );
		sidebar.AddChild( new PanelButton( "Steam Workshop", "open_in_new", "navitem", () =>
			EditorUtility.OpenFolder( $"https://steamcommunity.com/workshop/browse/?appid=590830&requiredtags%5B%5D={RequiredTag}" ) ) );

		var main = browser.Add.Panel( "catalog-main" );
		var toolbar = main.Add.Panel( "search-bar" );
		var kindToggle = toolbar.Add.Panel( "buttongroup pack-kind-toggle" );
		assetPacksButton = kindToggle.AddChild( new PanelButton( "Asset Packs", "workspaces", () => SetPackKind( AssetPackKind.AssetPack ) ) );
		editorPacksButton = kindToggle.AddChild( new PanelButton( "Editor Packs", "extension", () => SetPackKind( AssetPackKind.EditorPack ) ) );
		UpdatePackKindButtons();
		searchEntry = toolbar.AddChild( new Sandbox.UI.TextEntry { Placeholder = $"Search {PackPlural}…" } );
		searchEntry.OnTextEdited = value =>
		{
			value = value.Trim();
			if ( value == search ) return;
			if ( !subscribed && (search == "" || sort == Order.RankedByTextSearch) )
				sort = value == "" ? Order.RankedByVote : Order.RankedByTextSearch;
			search = value;
			Reset( debounce: true );
		};
		feedback = main.Add.Panel( "catalog-feedback" );
		status = feedback.Add.Label( "", "catalog-status" );
		retry = feedback.AddChild( new PanelButton( "Retry", null, "flatbutton", () => _ = MoreAsync( request.Token ) ) );
		grid = main.AddChild<VirtualGrid>();
		grid.AddClass( "pack-grid" );
		grid.ItemSize = new( 154, 188 );
		grid.OnCreateCell = CreateCard;
		grid.OnLastCell = () =>
		{
			if ( retry.Style.Display == DisplayMode.None ) _ = MoreAsync( request.Token );
		};
		details = Add.Panel( "pack-details" );
		details.Style.Display = DisplayMode.None;

		SandboxToolExtensions.WorkshopSubscriptionsChanged += OnSubscriptionsChanged;
		SandboxToolExtensions.SteamPersonaNameChanged += OnNameChanged;
	}

	void SortButton( string title, string icon, Order order )
	{
		var button = orders.AddChild( new PanelButton( title, icon, "navitem", () =>
		{
			if ( sort == order ) return;
			sort = order;
			Reset();
		} ) );
		button.Active = sort == order;
	}

	void UpdatePackKindButtons()
	{
		assetPacksButton.Active = packKind == AssetPackKind.AssetPack;
		editorPacksButton.Active = packKind == AssetPackKind.EditorPack;
	}

	void SetPackKind( AssetPackKind kind )
	{
		if ( kind == packKind ) return;
		if ( selected is not null ) Back();

		packKind = kind;
		window.Title = TitleFor( packKind );
		searchEntry.Placeholder = $"Search {PackPlural}…";
		UpdatePackKindButtons();
		Reset();
	}

	void ChangeSource( bool local )
	{
		if ( local == subscribed ) return;
		subscribed = local;
		sort = Order.RankedByVote;
		Reset();
	}

	void Reset( bool debounce = false )
	{
		request?.Cancel();
		request?.Dispose();
		request = new();
		browse.Active = !subscribed;
		subscriptions.Active = subscribed;
		orders.DeleteChildren( true );
		if ( !subscribed && search.Length > 0 ) SortButton( "Relevance", "search", Order.RankedByTextSearch );

		SortButton( subscribed ? "Best rated" : "Popular", subscribed ? "star" : "local_fire_department", Order.RankedByVote );
		if ( !subscribed ) SortButton( "Trending", "trending_up", Order.RankedByTrend );
		SortButton( "Most subscribed", "bookmarks", Order.RankedByTotalUniqueSubscriptions );
		SortButton( "Newest", "fiber_new", Order.RankedByPublicationDate );
		SortButton( "Recently updated", "update", Order.RankedByLastUpdatedDate );
		SortButton( "Most upvoted", "thumb_up", Order.RankedByVotesUp );

		foreach ( var id in votes.Where( pair => !pair.Value.Busy && pair.Key != selected?.Id ).Select( pair => pair.Key ).ToArray() )
			votes.Remove( id );

		items.Clear();
		ids.Clear();
		grid.Clear();
		grid.Items = items;
		ShowEmptyState();
		grid.ScrollOffset = Vector2.Zero;
		loading = false;
		var query = new Storage.Query
		{
			TagsRequired = { RequiredTag },
			SearchText = search,
			SubscribedOnly = subscribed,
			SortOrder = sort
		};
		next = query.Run;
		cursors.Clear();
		cursors.Add( "*" );
		_ = MoreAsync( request.Token, debounce );
	}

	async Task MoreAsync( CancellationToken token, bool debounce = false )
	{
		if ( loading || next is null || token.IsCancellationRequested ) return;
		loading = true;
		feedback.Style.Display = DisplayMode.Flex;
		retry.Style.Display = DisplayMode.None;
		status.Text = items.Count == 0 ? $"Loading {PackPlural}…" : "Loading more packs…";
		try
		{
			if ( debounce ) await System.Threading.Tasks.Task.Delay( 300, token );
			var previousCount = items.Count;
			do
			{
				var page = await next( token );
				token.ThrowIfCancellationRequested();

				if ( page.Failed )
				{
					status.Text = $"Steam couldn't load the {PackPlural}.";
					retry.Style.Display = DisplayMode.Flex;
					return;
				}

				items.AddRange( page.Items.Where( item => item.Id is not (0 or ulong.MaxValue) && ids.Add( item.Id ) ) );
				next = page.HasMoreResults() && cursors.Add( page.NextCursor ) ? page.GetNextResults : null;
			}
			while ( items.Count == previousCount && next is not null );

			grid.Items = items;
			ShowEmptyState();
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested ) { }
		catch ( Exception e )
		{
			if ( token.IsCancellationRequested ) return;
			status.Text = $"Couldn't load {PackPlural}. {e.Message}";
			retry.Style.Display = DisplayMode.Flex;
		}
		finally
		{
			if ( !token.IsCancellationRequested ) loading = false;
		}
	}

	void ShowEmptyState()
	{
		grid.Style.Display = items.Count == 0 ? DisplayMode.None : DisplayMode.Flex;
		feedback.SetClass( "empty", items.Count == 0 );
		feedback.Style.Display = items.Count == 0 ? DisplayMode.Flex : DisplayMode.None;
		status.Text = items.Count == 0 ? $"No matching {PackPlural}." : "";
	}

	void CreateCard( Panel cell, object data )
	{
		var item = (Item)data;
		cell.AddClass( "pack-card" );
		var card = cell.AddChild( new PanelButton() );
		card.AddClass( "flatbutton open-pack" );
		card.AddEventListener( "onclick", () => ShowDetails( item, card ) );
		AddPreview( card, item );
		card.Add.Label( item.Title, "card-title" );
		var byline = card.Add.Panel( "byline" );
		var bookmark = byline.Add.Icon( "bookmark", "subscribed-icon" );
		var author = byline.Add.Label( AuthorOf( item ), "author" );

		var actions = cell.Add.Panel( "card-actions" );
		actions.AddChild( new PanelButton( null, "download", "iconbutton", () => Install( item ) ) { Tooltip = "Install…" } );
		var toggle = actions.AddChild( new PanelButton( null, null, "iconbutton", () => ToggleSubscription( item ) ) );
		actions.AddChild( new PanelButton( null, "open_in_new", "iconbutton", () => OpenPage( item ) ) { Tooltip = "View Workshop Page" } );

		var controls = new CardControls( item, bookmark, toggle, author );
		cell.UserData = controls;
		UpdateCard( controls );
	}

	sealed record CardControls( Item Item, Panel Bookmark, PanelButton Toggle, PanelLabel Author );

	void UpdateCard( CardControls card )
	{
		var on = Storage.IsSubscribed( card.Item.Id );
		card.Bookmark.Style.Display = on ? DisplayMode.Flex : DisplayMode.None;
		card.Toggle.Icon = on ? "bookmark_remove" : "bookmark_add";
		card.Toggle.Tooltip = on ? "Unsubscribe" : "Subscribe";
	}

	static void AddPreview( Panel parent, Item item )
	{
		if ( string.IsNullOrEmpty( item.Thumbnail ) )
		{
			parent.Add.Icon( "inventory_2", "pack-image placeholder-image" );
		}
		else
		{
			parent.Add.Image( item.Thumbnail, "pack-image" );
		}
	}

	void Install( Item item ) => AssetPackInstaller.Open( Project.Current, item, packKind );

	static string AuthorOf( Item item ) => item.OwnerName ?? item.Owner?.Id.ToString() ?? "Unknown author";

	static void OpenPage( Item item ) => EditorUtility.OpenFolder( item.WorkshopUrl );

	void ToggleSubscription( Item item )
	{
		item.SetSubscribed( !Storage.IsSubscribed( item.Id ) );
	}

	void OnSubscriptionsChanged()
	{
		UpdateSubscriptions();
		if ( subscribed ) Reset();
	}

	void OnNameChanged( ulong id )
	{
		foreach ( var cell in grid.Children )
		{
			if ( cell.UserData is CardControls card && card.Item.Owner?.Id.ValueUnsigned == id )
				card.Author.Text = AuthorOf( card.Item );
		}

		if ( selected?.Owner?.Id.ValueUnsigned == id )
			selectedAuthor.Text = $"by {AuthorOf( selected )}";
	}

	void ShowDetails( Item item, PanelButton card )
	{
		selected = item;
		returnOffset = grid.ScrollOffset;
		returnCard = card;
		browser.Style.Display = DisplayMode.None;
		details.Style.Display = DisplayMode.Flex;

		var content = details.Add.Panel( "detail-body" );
		var summary = content.Add.Panel( "detail-summary" );
		AddHeaderArtwork( summary, item.Thumbnail );

		var bar = summary.Add.Panel( "detail-nav" );
		var back = bar.AddChild( new PanelButton( "Back", "arrow_back", "flatbutton", Back ) );
		var heading = summary.Add.Panel( "detail-heading" );
		heading.Add.Label( item.Title, "pack-title" ).Tooltip = item.Title;
		selectedAuthor = heading.Add.Label( $"by {AuthorOf( item )}", "author" );
		AddVoting( bar, heading, item );

		var metrics = heading.Add.Panel( "community" );
		AddMetric( metrics, "show_chart", $"{item.Score:P0} Steam score" );
		AddMetric( metrics, "group", $"{item.Subscriptions:n0} {(item.Subscriptions == 1 ? "subscriber" : "subscribers")}" );
		var comments = item.Comments;
		AddMetric( metrics, "chat_bubble_outline", $"{comments:n0} {(comments == 1 ? "comment" : "comments")}" );

		var reader = content.Add.Panel( "description-reader" );
		if ( !string.IsNullOrWhiteSpace( item.Description ) )
		{
			reader.Add.Label( "Description", "description-heading" );
			var scroll = reader.Add.Panel( "description-scroll" );
			scroll.Add.Label( item.Description, "description" );
		}

		var footer = content.Add.Panel( "detail-footer" );
		var facts = footer.Add.Panel( "facts" );
		AddFact( facts, "File size", ((long)item.Size).FormatBytes() );
		AddDate( facts, "Created", item.Created );
		AddDate( facts, "Last updated", item.Updated );

		if ( item.Tags.Count > 0 )
		{
			var tags = string.Join( ", ", item.Tags );
			AddFact( facts, "Tags", tags ).Tooltip = tags;
		}

		var id = item.Id.ToString();
		var idFact = AddFact( facts, "Workshop ID", id );
		idFact.AddChild( new PanelButton( null, "content_copy", "iconbutton", () => EditorUtility.Clipboard.Copy( id ) )
		{
			Tooltip = "Copy Workshop ID"
		} );

		var actions = footer.Add.Panel( "detail-actions" );
		subscriptionAction = actions.AddChild( new PanelButton( null, null, "flatbutton", () => ToggleSubscription( item ) ) );
		actions.AddChild( new PanelButton( "View Workshop Page", "open_in_new", "flatbutton", () => OpenPage( item ) ) );
		actions.AddChild( new PanelButton( "Install…", "download", "primarybutton", () => Install( item ) ) );

		UpdateSubscriptions();
		back.Focus();
	}

	static void AddMetric( Panel parent, string icon, string text )
	{
		var metric = parent.Add.Panel( "metric" );
		metric.Add.Icon( icon );
		metric.Add.Label( text );
	}

	static void AddDate( Panel facts, string name, DateTimeOffset value )
	{
		var available = value > DateTimeOffset.UnixEpoch;
		var fact = AddFact( facts, name, available ? value.Humanize() : "Unavailable" );
		if ( available ) fact.Tooltip = value.ToLocalTime().ToString( "f" );
	}

	static Panel AddFact( Panel facts, string name, string value )
	{
		var fact = facts.Add.Panel( "fact" );
		fact.Add.Label( name, "muted" );
		fact.Add.Label( value, "fact-value" );
		return fact;
	}

	void Back()
	{
		details.Style.Display = DisplayMode.None;
		details.DeleteChildren( true );
		selectedAuthor = null;
		selected = null;
		subscriptionAction = null;
		browser.Style.Display = DisplayMode.Flex;
		if ( returnCard.IsValid() ) returnCard.Focus();
		grid.ScrollOffset = returnOffset;
		returnCard = null;
	}

	protected override void OnEscape( PanelEvent e )
	{
		if ( selected is null )
		{
			base.OnEscape( e );
			return;
		}

		Back();
		e.StopPropagation();
	}

	void UpdateSubscriptions()
	{
		foreach ( var cell in grid.Children )
		{
			if ( cell.UserData is CardControls controls ) UpdateCard( controls );
		}

		if ( selected is not null )
		{
			var on = Storage.IsSubscribed( selected.Id );
			subscriptionAction.Icon = on ? "bookmark_remove" : "bookmark_add";
			subscriptionAction.Text = on ? "Unsubscribe" : "Subscribe";
		}
	}

	/// <summary>
	/// Cancels pending Steam queries when the browser closes.
	/// </summary>
	public override void OnDeleted()
	{
		SandboxToolExtensions.WorkshopSubscriptionsChanged -= OnSubscriptionsChanged;
		SandboxToolExtensions.SteamPersonaNameChanged -= OnNameChanged;
		request?.Cancel();
		request?.Dispose();
		base.OnDeleted();
	}
}
