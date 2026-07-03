// Copyright (c) Files Community
// Licensed under the MIT License.

using CommunityToolkit.WinUI;
using Files.App.Controls;
using Files.App.UserControls.Selection;
using Files.App.Utils.Storage;
using Files.App.ViewModels.Layouts;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System.Collections.Specialized;
using System.IO;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using SortDirection = Files.App.Data.Enums.SortDirection;

namespace Files.App.Views.Layouts
{
	/// <summary>
	/// Represents the browser page of Details View
	/// </summary>
	public sealed partial class DetailsLayoutPage : BaseGroupableLayoutPage
	{
		// Constants

		private const int TAG_TEXT_BLOCK = 1;
		private const int TREE_INSERT_CHUNK_SIZE = 100;
		private const string NAME_COLUMN_ID = "Name";

		// Fields

		private ListedItem? _nextItemToSelect;
		private DataGridHeader? draggedColumnHeader;
		private Dictionary<string, DetailsColumn>? detailsColumns;
		private readonly Dictionary<ListedItem, CancellationTokenSource> treeLoadCancellations = [];
		private readonly HashSet<string> treeFolderContentProbes = [];
		private readonly SemaphoreSlim treeFolderContentProbeThrottle = new(2);
		private CancellationTokenSource? treeRestoreCancellation;
		private HashSet<string>? pendingExpandedTreePaths;
		private string? pendingTreeRestorePath;
		private bool isUpdatingOptimizedTreeSelection;
		private bool isResettingOptimizedTreeProjection;
		private bool isOptimizedTreeRefreshQueued;
		private bool isDetailsLayoutActive;
		private Point columnDragStartPoint;

		/// <summary>
		/// This reference is used to prevent unnecessary icon reloading by only reloading icons when their
		/// size changes, even if the layout size changes (since some layout sizes share the same icon size).
		/// </summary>
		private uint currentIconSize;

		// Properties

		protected override ListViewBase ListViewBase => FileList;
		protected override SemanticZoom RootZoom => RootGridZoom;

		public ColumnsViewModel ColumnsViewModel { get; } = new();

		public DetailsTreeController OptimizedTreeController { get; }

		private bool IsOptimizedTreeProjectionEnabled
			=> UserSettingsService.LayoutSettingsService.UseOptimizedDetailsTreeProjection && !CollectionViewSource.IsSourceGrouped;

		private RelayCommand<string>? UpdateSortOptionsCommand { get; set; }

		public ScrollViewer? ContentScroller { get; private set; }

		private double maxWidthForRenameTextbox;
		public double MaxWidthForRenameTextbox
		{
			get => maxWidthForRenameTextbox;
			set
			{
				if (value != maxWidthForRenameTextbox)
				{
					maxWidthForRenameTextbox = value;
					NotifyPropertyChanged(nameof(MaxWidthForRenameTextbox));
				}
			}
		}

		/// <summary>
		/// Row height for items in the Details View
		/// </summary>
		public int RowHeight
		{
			get => LayoutSizeKindHelper.GetDetailsViewRowHeight((DetailsViewSizeKind)UserSettingsService.LayoutSettingsService.DetailsViewSize);
		}


		// Constructor

		public DetailsLayoutPage() : base()
		{
			InitializeComponent();
			DataContext = this;
			OptimizedTreeController = new(DispatcherQueue);
			var selectionRectangle = RectangleSelection.Create(FileList, SelectionRectangle, FileList_SelectionChanged);
			selectionRectangle.SelectionStarted += SelectionRectangle_SelectionStarted;
			selectionRectangle.SelectionEnded += SelectionRectangle_SelectionEnded;

			UpdateSortOptionsCommand = new RelayCommand<string>(x =>
			{
				if (!Enum.TryParse<SortOption>(x, out var val))
					return;
				if (FolderSettings.DirectorySortOption == val)
				{
					FolderSettings.DirectorySortDirection = (SortDirection)(((int)FolderSettings.DirectorySortDirection + 1) % 2);
				}
				else
				{
					FolderSettings.DirectorySortOption = val;
					FolderSettings.DirectorySortDirection = SortDirection.Ascending;
				}
			});

			InitializeDetailsColumnReordering();
		}

		// Methods

		private void InitializeDetailsColumnReordering()
		{
			detailsColumns = new()
			{
				["GitStatus"] = CreateDetailsColumn(GitStatusColumnDefinition, GitStatusColumnHeaderGridSplitter, GitStatusHeader, "ItemGitStatusTextBlock", ColumnsViewModel.GitStatusColumn),
				["GitLastCommitDate"] = CreateDetailsColumn(GitLastCommitDateColumnDefinition, GitLastCommitDateHeaderGridSplitter, GitLastCommitDateHeader, "ItemGitLastCommitDateTextBlock", ColumnsViewModel.GitLastCommitDateColumn),
				["GitLastCommitMessage"] = CreateDetailsColumn(GitLastCommitMessageColumnDefinition, GitLastCommitMessageHeaderGridSplitter, GitLastCommitMessageHeader, "ItemGitLastCommitMessageTextBlock", ColumnsViewModel.GitLastCommitMessageColumn),
				["GitCommitAuthor"] = CreateDetailsColumn(GitCommitAuthorColumnDefinition, GitCommitAuthorHeaderGridSplitter, GitCommitAuthorHeader, "ItemGitCommitAuthorTextBlock", ColumnsViewModel.GitCommitAuthorColumn),
				["GitLastCommitSha"] = CreateDetailsColumn(GitLastCommitShaColumnDefinition, GitLastCommitShaHeaderGridSplitter, GitLastCommitShaHeader, "ItemGitLastCommitShaTextBlock", ColumnsViewModel.GitLastCommitShaColumn),
				["Tag"] = CreateDetailsColumn(Column4, TagColumnHeaderGridSplitter, TagHeader, "ItemTagGrid", ColumnsViewModel.TagColumn),
				["Path"] = CreateDetailsColumn(Column5, PathColumnHeaderGridSplitter, PathHeader, "ItemPath", ColumnsViewModel.PathColumn),
				["OriginalPath"] = CreateDetailsColumn(Column6, OriginalPathColumnHeaderGridSplitter, OriginalPathHeader, "ItemOriginalPath", ColumnsViewModel.OriginalPathColumn),
				["DateDeleted"] = CreateDetailsColumn(Column7, DateDeletedColumnHeaderGridSplitter, DateDeletedHeader, "ItemDateDeleted", ColumnsViewModel.DateDeletedColumn),
				["DateModified"] = CreateDetailsColumn(Column8, DateModifiedColumnHeaderGridSplitter, DateModifiedHeader, "ItemDateModified", ColumnsViewModel.DateModifiedColumn),
				["DateCreated"] = CreateDetailsColumn(Column9, DateCreatedColumnHeaderGridSplitter, DateCreatedHeader, "ItemDateCreated", ColumnsViewModel.DateCreatedColumn),
				["ItemType"] = CreateDetailsColumn(Column10, ItemTypeColumnHeaderGridSplitter, FileTypeHeader, "ItemType", ColumnsViewModel.ItemTypeColumn),
				["Size"] = CreateDetailsColumn(Column11, SizeColumnHeaderGridSplitter, ItemSizeHeader, "ItemSize", ColumnsViewModel.SizeColumn),
				["Status"] = CreateDetailsColumn(Column12, StatusColumnHeaderGridSplitter, SyncStatusHeader, "ItemStatus", ColumnsViewModel.StatusColumn),
			};

			foreach (var (columnId, column) in detailsColumns)
			{
				column.Header.CanDrag = true;
				column.Header.AllowDrop = true;
				column.Header.Tag = columnId;
				column.Header.AddHandler(PointerPressedEvent, new PointerEventHandler(ColumnHeader_PointerPressed), true);
				column.Header.AddHandler(PointerMovedEvent, new PointerEventHandler(ColumnHeader_PointerMoved), true);
				column.Header.AddHandler(PointerReleasedEvent, new PointerEventHandler(ColumnHeader_PointerReleased), true);
				column.Header.DragStarting += ColumnHeader_DragStarting;
				column.Header.AddHandler(DragOverEvent, new DragEventHandler(ColumnHeader_DragOver), true);
				column.Header.AddHandler(DropEvent, new DragEventHandler(ColumnHeader_Drop), true);
			}
		}

		private DetailsColumn CreateDetailsColumn(
			ColumnDefinition definition,
			Files.App.Controls.GridSplitter splitter,
			DataGridHeader header,
			string itemElementName,
			DetailsLayoutColumnItem column)
			=> new(
				definition,
				HeaderGrid.ColumnDefinitions[Grid.GetColumn(splitter)],
				header,
				splitter,
				itemElementName,
				column);

		private void ColumnHeader_PointerPressed(object sender, PointerRoutedEventArgs e)
		{
			if (sender is not DataGridHeader header ||
				header.Tag is not string columnId ||
				!IsReorderableColumn(columnId) ||
				!e.GetCurrentPoint(header).Properties.IsLeftButtonPressed)
			{
				return;
			}

			draggedColumnHeader = header;
			columnDragStartPoint = e.GetCurrentPoint(header).Position;
		}

		private async void ColumnHeader_PointerMoved(object sender, PointerRoutedEventArgs e)
		{
			if (draggedColumnHeader is null ||
				sender is not DataGridHeader header ||
				draggedColumnHeader != header ||
				!e.GetCurrentPoint(header).Properties.IsLeftButtonPressed)
			{
				return;
			}

			var currentPoint = e.GetCurrentPoint(header).Position;
			if (Math.Abs(currentPoint.X - columnDragStartPoint.X) < 4 &&
				Math.Abs(currentPoint.Y - columnDragStartPoint.Y) < 4)
			{
				return;
			}

			draggedColumnHeader = null;
			await header.StartDragAsync(e.GetCurrentPoint(header));
		}

		private void ColumnHeader_PointerReleased(object sender, PointerRoutedEventArgs e)
		{
			draggedColumnHeader = null;
		}

		private void ColumnHeader_DragStarting(UIElement sender, DragStartingEventArgs e)
		{
			if (sender is not FrameworkElement { Tag: string columnId } || !IsReorderableColumn(columnId))
				return;

			e.Data.Properties.Add("detailsColumnId", columnId);
			e.AllowedOperations = DataPackageOperation.Move;
		}

		private void ColumnHeader_DragOver(object sender, DragEventArgs e)
		{
			if (!TryGetDraggedColumnId(e, out var sourceColumnId) ||
				sender is not FrameworkElement { Tag: string targetColumnId } ||
				sourceColumnId == targetColumnId ||
				!IsReorderableColumn(targetColumnId))
			{
				e.AcceptedOperation = DataPackageOperation.None;
				return;
			}

			e.AcceptedOperation = DataPackageOperation.Move;
			e.DragUIOverride.IsCaptionVisible = true;
			e.DragUIOverride.Caption = Strings.MoveItemsDialogPrimaryButtonText.GetLocalizedResource();
		}

		private void ColumnHeader_Drop(object sender, DragEventArgs e)
		{
			if (!TryGetDraggedColumnId(e, out var sourceColumnId) ||
				sender is not FrameworkElement { Tag: string targetColumnId } ||
				sourceColumnId == targetColumnId ||
				!IsReorderableColumn(targetColumnId))
			{
				return;
			}

			var orderedColumns = ColumnsViewModel.GetColumnOrder();
			var sourceIndex = orderedColumns.IndexOf(sourceColumnId);
			var targetIndex = orderedColumns.IndexOf(targetColumnId);

			if (sourceIndex < 0 || targetIndex < 0)
				return;

			orderedColumns.RemoveAt(sourceIndex);
			if (sourceIndex < targetIndex)
				targetIndex--;

			orderedColumns.Insert(targetIndex, sourceColumnId);
			ColumnsViewModel.ColumnOrder = string.Join(',', orderedColumns);

			ApplyDetailsColumnOrder();
			FolderSettings.ColumnsViewModel = ColumnsViewModel;
		}

		private static bool TryGetDraggedColumnId(DragEventArgs e, out string columnId)
		{
			if (e.DataView.Properties.TryGetValue("detailsColumnId", out var value) && value is string id)
			{
				columnId = id;
				return true;
			}

			columnId = string.Empty;
			return false;
		}

		private bool IsReorderableColumn(string columnId)
			=> detailsColumns?.ContainsKey(columnId) is true;

		private void ApplyDetailsColumnOrder()
		{
			if (detailsColumns is null)
				return;

			ColumnsViewModel.ColumnOrder = ColumnsViewModel.ColumnOrder;

			var columnDefinitions = HeaderGrid.ColumnDefinitions;
			foreach (var column in detailsColumns.Values)
			{
				columnDefinitions.Remove(column.Definition);
				columnDefinitions.Remove(column.SplitterDefinition);
			}

			var insertIndex = 4;
			foreach (var columnId in ColumnsViewModel.GetColumnOrder())
			{
				var column = detailsColumns[columnId];
				columnDefinitions.Insert(insertIndex, column.Definition);
				columnDefinitions.Insert(insertIndex + 1, column.SplitterDefinition);

				Grid.SetColumn(column.Header, insertIndex);
				Grid.SetColumn(column.Splitter, insertIndex + 1);

				insertIndex += 2;
			}

			ApplyDetailsColumnOrderToRealizedItems();
		}

		private void ApplyDetailsColumnOrderToRealizedItems()
		{
			foreach (var item in FileList.Items)
			{
				if (FileList.ContainerFromItem(item) is ListViewItem listViewItem &&
					listViewItem.FindDescendant<UserControl>()?.Content is StackPanel stackPanel)
				{
					ApplyDetailsColumnOrder(stackPanel);
				}
			}
		}

		private void ApplyDetailsColumnOrder(StackPanel stackPanel)
		{
			if (detailsColumns is null)
				return;

			var elementsByColumnId = detailsColumns
				.Select(x => (ColumnId: x.Key, Element: stackPanel.Children.OfType<FrameworkElement>().FirstOrDefault(element => element.Name == x.Value.ItemElementName)))
				.Where(x => x.Element is not null)
				.ToDictionary(x => x.ColumnId, x => x.Element!);

			foreach (var element in elementsByColumnId.Values)
				stackPanel.Children.Remove(element);

			var insertIndex = Math.Min(2, stackPanel.Children.Count);
			foreach (var columnId in ColumnsViewModel.GetColumnOrder())
			{
				if (elementsByColumnId.TryGetValue(columnId, out var element))
					stackPanel.Children.Insert(insertIndex++, element);
			}
		}

		protected override void ItemManipulationModel_ScrollIntoViewInvoked(object? sender, ListedItem e)
		{
			FileList.ScrollIntoView(e);
			ContentScroller?.ChangeView(null, FileList.Items.IndexOf(e) * RowHeight, null, true); // Scroll to index * item height
		}

		protected override void ItemManipulationModel_ScrollToTopInvoked(object? sender, EventArgs e)
		{
			ContentScroller?.ChangeView(null, 0, null, true);
		}

		protected override void ItemManipulationModel_FocusSelectedItemsInvoked(object? sender, EventArgs e)
		{
			if (SelectedItems?.Any() ?? false)
			{
				FileList.ScrollIntoView(SelectedItems.Last());
				ContentScroller?.ChangeView(null, FileList.Items.IndexOf(SelectedItems.Last()) * RowHeight, null, false);
				(FileList.ContainerFromItem(SelectedItems.Last()) as ListViewItem)?.Focus(FocusState.Keyboard);
			}
		}

		protected override void ItemManipulationModel_AddSelectedItemInvoked(object? sender, ListedItem e)
		{
			if (NextRenameIndex != 0)
			{
				_nextItemToSelect = e;
				FileList.LayoutUpdated += FileList_LayoutUpdated;
			}
			else if (FileList?.Items.Contains(e) ?? false)
				FileList!.SelectedItems.Add(e);
		}

		protected override void ItemManipulationModel_RemoveSelectedItemInvoked(object? sender, ListedItem e)
		{
			if (FileList?.Items.Contains(e) ?? false)
				FileList.SelectedItems.Remove(e);
		}

		protected override void OnNavigatedTo(NavigationEventArgs eventArgs)
		{
			if (eventArgs.Parameter is NavigationArguments navArgs)
				navArgs.FocusOnNavigation = true;

			base.OnNavigatedTo(eventArgs);
			isDetailsLayoutActive = true;

			currentIconSize = LayoutSizeKindHelper.GetIconSize(FolderLayoutModes.DetailsView);

			if (FolderSettings?.ColumnsViewModel is not null)
			{
				// Don't assign the columns view model directly, instead update each property individually using the Update method.
				// This is done to workaround a bug where CsWinRT doesn't properly track the memory of the object so that
				// an invalid memory access can occur when the object is moved.
				// See https://github.com/microsoft/CsWinRT/issues/1834.
				ColumnsViewModel.DateCreatedColumn.Update(FolderSettings.ColumnsViewModel.DateCreatedColumn);
				ColumnsViewModel.DateDeletedColumn.Update(FolderSettings.ColumnsViewModel.DateDeletedColumn);
				ColumnsViewModel.DateModifiedColumn.Update(FolderSettings.ColumnsViewModel.DateModifiedColumn);
				ColumnsViewModel.IconColumn.Update(FolderSettings.ColumnsViewModel.IconColumn);
				ColumnsViewModel.ItemTypeColumn.Update(FolderSettings.ColumnsViewModel.ItemTypeColumn);
				ColumnsViewModel.NameColumn.Update(FolderSettings.ColumnsViewModel.NameColumn);
				ColumnsViewModel.PathColumn.Update(FolderSettings.ColumnsViewModel.PathColumn);
				ColumnsViewModel.OriginalPathColumn.Update(FolderSettings.ColumnsViewModel.OriginalPathColumn);
				ColumnsViewModel.SizeColumn.Update(FolderSettings.ColumnsViewModel.SizeColumn);
				ColumnsViewModel.StatusColumn.Update(FolderSettings.ColumnsViewModel.StatusColumn);
				ColumnsViewModel.TagColumn.Update(FolderSettings.ColumnsViewModel.TagColumn);
				ColumnsViewModel.GitStatusColumn.Update(FolderSettings.ColumnsViewModel.GitStatusColumn);
				ColumnsViewModel.GitLastCommitDateColumn.Update(FolderSettings.ColumnsViewModel.GitLastCommitDateColumn);
				ColumnsViewModel.GitLastCommitMessageColumn.Update(FolderSettings.ColumnsViewModel.GitLastCommitMessageColumn);
				ColumnsViewModel.GitCommitAuthorColumn.Update(FolderSettings.ColumnsViewModel.GitCommitAuthorColumn);
				ColumnsViewModel.GitLastCommitShaColumn.Update(FolderSettings.ColumnsViewModel.GitLastCommitShaColumn);
				ColumnsViewModel.ColumnOrder = FolderSettings.ColumnsViewModel.ColumnOrder;
			}

			ApplyDetailsColumnOrder();

			ParentShellPageInstance.ShellViewModel.EnabledGitProperties = GetEnabledGitProperties(ColumnsViewModel);

			FolderSettings.LayoutModeChangeRequested += FolderSettings_LayoutModeChangeRequested;
			FolderSettings.SortDirectionPreferenceUpdated += FolderSettings_SortDirectionPreferenceUpdated;
			FolderSettings.SortOptionPreferenceUpdated += FolderSettings_SortOptionPreferenceUpdated;
			FolderSettings.SortDirectoriesAlongsideFilesPreferenceUpdated += FolderSettings_SortDirectoriesAlongsideFilesPreferenceUpdated;
			FolderSettings.SortFilesFirstPreferenceUpdated += FolderSettings_SortFilesFirstPreferenceUpdated;
			ParentShellPageInstance.ShellViewModel.PageTypeUpdated += FilesystemViewModel_PageTypeUpdated;
			ParentShellPageInstance.ShellViewModel.ItemLoadStatusChanged += ShellViewModel_ItemLoadStatusChanged;
			ParentShellPageInstance.ShellViewModel.FilesAndFolders.CollectionChanged += FilesAndFolders_CollectionChanged;
			UserSettingsService.LayoutSettingsService.PropertyChanged += LayoutSettingsService_PropertyChanged;

			var parameters = (NavigationArguments)eventArgs.Parameter;
			if (parameters.IsLayoutSwitch)
				_ = ReloadItemIconsAsync();

			FilesystemViewModel_PageTypeUpdated(null, new PageTypeUpdatedEventArgs()
			{
				IsTypeCloudDrive = InstanceViewModel?.IsPageTypeCloudDrive ?? false,
				IsTypeRecycleBin = InstanceViewModel?.IsPageTypeRecycleBin ?? false,
				IsTypeGitRepository = InstanceViewModel?.IsGitRepository ?? false,
				IsTypeSearchResults = InstanceViewModel?.IsPageTypeSearchResults ?? false
			});

			RootGrid_SizeChanged(null, null);

			SetItemContainerStyle();
			ResetOptimizedTreeProjection();
		}

		protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
		{
			base.OnNavigatingFrom(e);
			isDetailsLayoutActive = false;
			isOptimizedTreeRefreshQueued = false;
			FolderSettings.LayoutModeChangeRequested -= FolderSettings_LayoutModeChangeRequested;
			FolderSettings.SortDirectionPreferenceUpdated -= FolderSettings_SortDirectionPreferenceUpdated;
			FolderSettings.SortOptionPreferenceUpdated -= FolderSettings_SortOptionPreferenceUpdated;
			FolderSettings.SortDirectoriesAlongsideFilesPreferenceUpdated -= FolderSettings_SortDirectoriesAlongsideFilesPreferenceUpdated;
			FolderSettings.SortFilesFirstPreferenceUpdated -= FolderSettings_SortFilesFirstPreferenceUpdated;
			ParentShellPageInstance.ShellViewModel.PageTypeUpdated -= FilesystemViewModel_PageTypeUpdated;
			ParentShellPageInstance.ShellViewModel.ItemLoadStatusChanged -= ShellViewModel_ItemLoadStatusChanged;
			ParentShellPageInstance.ShellViewModel.FilesAndFolders.CollectionChanged -= FilesAndFolders_CollectionChanged;
			UserSettingsService.LayoutSettingsService.PropertyChanged -= LayoutSettingsService_PropertyChanged;
			CancelTreeRestore();
			OptimizedTreeController.Clear();
		}

		private void FilesAndFolders_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
		{
			if (isResettingOptimizedTreeProjection ||
				isOptimizedTreeRefreshQueued ||
				!isDetailsLayoutActive ||
				!IsOptimizedTreeProjectionEnabled ||
				ParentShellPageInstance is null)
			{
				return;
			}

			if (OptimizedTreeController.TryApplyRootCollectionChange(e, out var removedItems))
			{
				SetOptimizedTreeItemsSelected(removedItems, false);
				return;
			}

			QueueOptimizedTreeProjectionRefreshPreservingExpansion();
		}

		private void ShellViewModel_ItemLoadStatusChanged(object sender, ItemLoadStatusChangedEventArgs e)
		{
			if (CollectionViewSource.IsSourceGrouped || ParentShellPageInstance is null)
				return;

			if (e.Status is ItemLoadStatusChangedEventArgs.ItemLoadStatus.Starting)
			{
				var expandedPaths = GetActiveExpandedTreePaths();

				if (expandedPaths.Count == 0)
					return;

				CancelTreeRestore();
				pendingExpandedTreePaths = expandedPaths;
				pendingTreeRestorePath = ParentShellPageInstance.ShellViewModel.WorkingDirectory;
			}
			else if (e.Status is ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete &&
				pendingExpandedTreePaths is { Count: > 0 } expandedPaths &&
				string.Equals(pendingTreeRestorePath, e.Path, StringComparison.OrdinalIgnoreCase))
			{
				ResetOptimizedTreeProjection();
				pendingExpandedTreePaths = null;
				pendingTreeRestorePath = null;
				var restoreCancellation = new CancellationTokenSource();
				treeRestoreCancellation = restoreCancellation;
				_ = DispatcherQueue.EnqueueOrInvokeAsync(() => RestoreExpandedTreeNodesAsync(expandedPaths, e.Path!, restoreCancellation.Token));
			}
			else if (e.Status is ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete)
			{
				ResetOptimizedTreeProjection();
			}
		}

		private void ResetOptimizedTreeProjection()
		{
			if (ParentShellPageInstance is null)
				return;

			isResettingOptimizedTreeProjection = true;
			try
			{
				if (CollectionViewSource.IsSourceGrouped)
				{
					CancelTreeRestore();
					var removedItems = OptimizedTreeController.Clear();
					SetOptimizedTreeItemsSelected(removedItems, false);
					return;
				}

				if (UserSettingsService.LayoutSettingsService.UseOptimizedDetailsTreeProjection)
				{
					NormalizeLegacyTreeSource();
					var removedItems = OptimizedTreeController.Reset(ParentShellPageInstance.ShellViewModel.FilesAndFolders);
					SetOptimizedTreeItemsSelected(removedItems, false);
				}
				else
				{
					var removedItems = OptimizedTreeController.Clear();
					SetOptimizedTreeItemsSelected(removedItems, false);
				}
			}
			finally
			{
				isResettingOptimizedTreeProjection = false;
			}

			ApplyOptimizedTreeProjectionSource();
		}

		private void RefreshOptimizedTreeProjectionPreservingExpansion()
		{
			if (!IsOptimizedTreeProjectionEnabled || ParentShellPageInstance is null)
				return;

			var expandedPaths = OptimizedTreeController.GetExpandedPaths();

			CancelTreeRestore();
			var workingDirectory = ParentShellPageInstance.ShellViewModel.WorkingDirectory;
			ResetOptimizedTreeProjection();

			if (expandedPaths.Count == 0)
				return;

			var restoreCancellation = new CancellationTokenSource();
			treeRestoreCancellation = restoreCancellation;
			_ = DispatcherQueue.EnqueueOrInvokeAsync(() => RestoreExpandedTreeNodesAsync(expandedPaths, workingDirectory, restoreCancellation.Token));
		}

		private void QueueOptimizedTreeProjectionRefreshPreservingExpansion()
		{
			if (isOptimizedTreeRefreshQueued ||
				!isDetailsLayoutActive ||
				!IsOptimizedTreeProjectionEnabled ||
				ParentShellPageInstance is null)
			{
				return;
			}

			isOptimizedTreeRefreshQueued = true;
			_ = DispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				isOptimizedTreeRefreshQueued = false;
				if (!isDetailsLayoutActive)
					return;

				RefreshOptimizedTreeProjectionPreservingExpansion();
			});
		}

		private void NormalizeLegacyTreeSource()
		{
			if (ParentShellPageInstance is null)
				return;

			var visibleItems = ParentShellPageInstance.ShellViewModel.FilesAndFolders;
			for (int i = 0; i < visibleItems.Count;)
			{
				if (visibleItems[i].TreeDepth == 0)
				{
					visibleItems[i].SetTreeNodeState(0, false, false, visibleItems[i].IsTreeKnownEmpty);
					i++;
					continue;
				}

				var startIndex = i;
				while (i < visibleItems.Count && visibleItems[i].TreeDepth > 0)
				{
					FileList.SelectedItems.Remove(visibleItems[i]);
					i++;
				}

				visibleItems.RemoveRange(startIndex, i - startIndex);
				i = startIndex;
			}
		}

		private void ApplyOptimizedTreeProjectionSource()
		{
			if (ParentShellPageInstance is null || CollectionViewSource.IsSourceGrouped)
				return;

			var source = UserSettingsService.LayoutSettingsService.UseOptimizedDetailsTreeProjection
				? OptimizedTreeController.VisibleItems
				: ParentShellPageInstance.ShellViewModel.FilesAndFolders;

			if (ReferenceEquals(CollectionViewSource.Source, source))
				return;

			CollectionViewSource = new()
			{
				IsSourceGrouped = false,
				Source = source
			};
		}

		protected override void UpdateCollectionViewSource()
		{
			base.UpdateCollectionViewSource();

			if (isDetailsLayoutActive)
				ResetOptimizedTreeProjection();
		}

		private IEnumerable<ListedItem> EnumerateActiveTreeItems()
		{
			if (IsOptimizedTreeProjectionEnabled)
				return OptimizedTreeController.VisibleItems;

			return ParentShellPageInstance?.ShellViewModel.FilesAndFolders ?? [];
		}

		private HashSet<string> GetActiveExpandedTreePaths()
		{
			if (IsOptimizedTreeProjectionEnabled)
				return OptimizedTreeController.GetExpandedPaths();

			return EnumerateActiveTreeItems()
				.Where(item => item.IsTreeExpanded)
				.Select(item => item.ItemPath)
				.Where(path => !string.IsNullOrWhiteSpace(path))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
		}

		private async Task RestoreExpandedTreeNodesAsync(IEnumerable<string> expandedPaths, string workingDirectory, CancellationToken cancellationToken)
		{
			try
			{
				if (ParentShellPageInstance is null ||
					!string.Equals(ParentShellPageInstance.ShellViewModel.WorkingDirectory, workingDirectory, StringComparison.OrdinalIgnoreCase))
				{
					return;
				}

				foreach (var path in expandedPaths.OrderBy(path => path.Length))
				{
					cancellationToken.ThrowIfCancellationRequested();
					var item = GetActiveTreeItemByPath(path);
					if (item is null)
						continue;

					if (IsOptimizedTreeProjectionEnabled)
						await ExpandOptimizedTreeNodeAsync(item, cancellationToken);
					else
						await ExpandTreeNodeAsync(item);
				}
			}
			catch (OperationCanceledException)
			{
			}
			finally
			{
				if (treeRestoreCancellation?.Token == cancellationToken)
				{
					treeRestoreCancellation.Dispose();
					treeRestoreCancellation = null;
				}
			}
		}

		private ListedItem? GetActiveTreeItemByPath(string path)
		{
			if (IsOptimizedTreeProjectionEnabled)
			{
				return OptimizedTreeController.TryGetVisibleItemByPath(path, out var item)
					? item
					: null;
			}

			return EnumerateActiveTreeItems().FirstOrDefault(item => string.Equals(item.ItemPath, path, StringComparison.OrdinalIgnoreCase));
		}

		private void CancelTreeRestore()
		{
			treeRestoreCancellation?.Cancel();
			treeRestoreCancellation?.Dispose();
			treeRestoreCancellation = null;
			pendingExpandedTreePaths = null;
			pendingTreeRestorePath = null;
		}

		private void LayoutSettingsService_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName == nameof(ILayoutSettingsService.UseOptimizedDetailsTreeProjection))
			{
				CancelTreeRestore();
				ResetOptimizedTreeProjection();
			}
			else if (e.PropertyName == nameof(ILayoutSettingsService.DetailsViewSize))
			{
				// Get current scroll position
				var previousOffset = ContentScroller?.VerticalOffset;

				NotifyPropertyChanged(nameof(RowHeight));

				// Update the container style to match the item size
				SetItemContainerStyle();

				// Restore correct scroll position
				ContentScroller?.ChangeView(null, previousOffset, null);

				// Check if icons need to be reloaded
				var newIconSize = LayoutSizeKindHelper.GetIconSize(FolderLayoutModes.DetailsView);
				if (newIconSize != currentIconSize)
				{
					currentIconSize = newIconSize;
					_ = ReloadItemIconsAsync();
				}
			}
			else
			{
				var settings = sender as ILayoutSettingsService;
				var isDefaultPath = FolderSettings?.IsPathUsingDefaultLayout(ParentShellPageInstance?.ShellViewModel.CurrentFolder?.ItemPath);
				if (settings is not null && (isDefaultPath ?? true))
				{
					switch (e.PropertyName)
					{
						case nameof(ILayoutSettingsService.ShowFileTagColumn):
							ColumnsViewModel.TagColumn.UserCollapsed = !settings.ShowFileTagColumn;
							break;
						case nameof(ILayoutSettingsService.ShowSizeColumn):
							ColumnsViewModel.SizeColumn.UserCollapsed = !settings.ShowSizeColumn;
							break;
						case nameof(ILayoutSettingsService.ShowTypeColumn):
							ColumnsViewModel.ItemTypeColumn.UserCollapsed = !settings.ShowTypeColumn;
							break;
						case nameof(ILayoutSettingsService.ShowDateCreatedColumn):
							ColumnsViewModel.DateCreatedColumn.UserCollapsed = !settings.ShowDateCreatedColumn;
							break;
						case nameof(ILayoutSettingsService.ShowDateColumn):
							ColumnsViewModel.DateModifiedColumn.UserCollapsed = !settings.ShowDateColumn;
							break;
					}
				}
			}
		}

		/// <summary>
		/// Sets the item size and spacing
		/// </summary>
		private void SetItemContainerStyle()
		{
			if (UserSettingsService.LayoutSettingsService.DetailsViewSize == DetailsViewSizeKind.Compact)
			{
				// Toggle style to force item size to update
				FileList.ItemContainerStyle = RegularItemContainerStyle;

				// Set correct style
				FileList.ItemContainerStyle = CompactItemContainerStyle;
			}
			else
			{
				// Toggle style to force item size to update
				FileList.ItemContainerStyle = CompactItemContainerStyle;

				// Set correct style
				FileList.ItemContainerStyle = RegularItemContainerStyle;
			}

			// Set the width of the icon column. The value is increased by 4px to account for icon overlays.
			ColumnsViewModel.IconColumn.UserLength = new GridLength(LayoutSizeKindHelper.GetIconSize(FolderLayoutModes.DetailsView) + 4);
		}

		private void FileList_LayoutUpdated(object? sender, object e)
		{
			FileList.LayoutUpdated -= FileList_LayoutUpdated;
			TryStartRenameNextItem(_nextItemToSelect!);
			_nextItemToSelect = null;
		}

		private void FolderSettings_SortOptionPreferenceUpdated(object? sender, SortOption e)
		{
			UpdateSortIndicator();
			QueueOptimizedTreeProjectionRefreshPreservingExpansion();
		}

		private void FolderSettings_SortDirectionPreferenceUpdated(object? sender, SortDirection e)
		{
			UpdateSortIndicator();
			QueueOptimizedTreeProjectionRefreshPreservingExpansion();
		}

		private void FolderSettings_SortDirectoriesAlongsideFilesPreferenceUpdated(object? sender, bool e)
		{
			QueueOptimizedTreeProjectionRefreshPreservingExpansion();
		}

		private void FolderSettings_SortFilesFirstPreferenceUpdated(object? sender, bool e)
		{
			QueueOptimizedTreeProjectionRefreshPreservingExpansion();
		}

		private void UpdateSortIndicator()
		{
			NameHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.Name ? FolderSettings.DirectorySortDirection : null;
			TagHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.FileTag ? FolderSettings.DirectorySortDirection : null;
			PathHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.Path ? FolderSettings.DirectorySortDirection : null;
			OriginalPathHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.OriginalFolder ? FolderSettings.DirectorySortDirection : null;
			DateDeletedHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.DateDeleted ? FolderSettings.DirectorySortDirection : null;
			DateModifiedHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.DateModified ? FolderSettings.DirectorySortDirection : null;
			DateCreatedHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.DateCreated ? FolderSettings.DirectorySortDirection : null;
			FileTypeHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.FileType ? FolderSettings.DirectorySortDirection : null;
			ItemSizeHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.Size ? FolderSettings.DirectorySortDirection : null;
			SyncStatusHeader.ColumnSortOption = FolderSettings.DirectorySortOption == SortOption.SyncStatus ? FolderSettings.DirectorySortDirection : null;
		}

		private void FilesystemViewModel_PageTypeUpdated(object? sender, PageTypeUpdatedEventArgs e)
		{
			if (e.IsTypeRecycleBin)
			{
				ColumnsViewModel.OriginalPathColumn.Show();
				ColumnsViewModel.DateDeletedColumn.Show();
			}
			else
			{
				ColumnsViewModel.OriginalPathColumn.Hide();
				ColumnsViewModel.DateDeletedColumn.Hide();
			}

			if (e.IsTypeCloudDrive)
				ColumnsViewModel.StatusColumn.Show();
			else
				ColumnsViewModel.StatusColumn.Hide();

			if (e.IsTypeGitRepository && !e.IsTypeSearchResults)
			{
				ColumnsViewModel.GitCommitAuthorColumn.Show();
				ColumnsViewModel.GitLastCommitDateColumn.Show();
				ColumnsViewModel.GitLastCommitMessageColumn.Show();
				ColumnsViewModel.GitLastCommitShaColumn.Show();
				ColumnsViewModel.GitStatusColumn.Show();
			}
			else
			{
				ColumnsViewModel.GitCommitAuthorColumn.Hide();
				ColumnsViewModel.GitLastCommitDateColumn.Hide();
				ColumnsViewModel.GitLastCommitMessageColumn.Hide();
				ColumnsViewModel.GitLastCommitShaColumn.Hide();
				ColumnsViewModel.GitStatusColumn.Hide();
			}

			if (e.IsTypeSearchResults)
				ColumnsViewModel.PathColumn.Show();
			else
				ColumnsViewModel.PathColumn.Hide();

			UpdateSortIndicator();
		}

		private void FolderSettings_LayoutModeChangeRequested(object? sender, LayoutModeEventArgs e)
		{

		}

		protected override void OnSelectionChanged(SelectionChangedEventArgs e)
		{
			foreach (var item in e.AddedItems)
				SetCheckboxSelectionState(item);

			foreach (var item in e.RemovedItems)
				SetCheckboxSelectionState(item);

			if (IsOptimizedTreeProjectionEnabled && !isUpdatingOptimizedTreeSelection)
				UpdateOptimizedTreeSelection(e);
		}

		private void UpdateOptimizedTreeSelection(SelectionChangedEventArgs e)
		{
			var removedItems = new List<ListedItem>();
			var itemsToDeselect = new List<ListedItem>();
			var queuedItemsToDeselect = new HashSet<ListedItem>();
			foreach (var removedItem in e.RemovedItems)
			{
				if (removedItem is not ListedItem item)
					continue;

				removedItems.Add(item);

				OptimizedTreeController.AddVisibleAncestors(item, itemsToDeselect, queuedItemsToDeselect);
				OptimizedTreeController.AddVisibleDescendants(item, itemsToDeselect, queuedItemsToDeselect);
			}

			SetOptimizedTreeItemsSelected(itemsToDeselect, false);

			var addedItems = new List<ListedItem>();
			var itemsToSelect = new List<ListedItem>();
			var queuedItemsToSelect = new HashSet<ListedItem>();
			foreach (var addedItem in e.AddedItems)
			{
				if (addedItem is not ListedItem item)
					continue;

				addedItems.Add(item);

				OptimizedTreeController.AddVisibleDescendants(item, itemsToSelect, queuedItemsToSelect);
			}

			SetOptimizedTreeItemsSelected(itemsToSelect, true);

			SelectOptimizedTreeAncestorsWithAllChildrenSelected(addedItems);
		}

		private void SelectOptimizedTreeAncestorsWithAllChildrenSelected(IReadOnlyList<ListedItem> items)
		{
			if (items.Count == 0)
				return;

			var selectedItems = FileList.SelectedItems.OfType<ListedItem>().ToHashSet();
			SetOptimizedTreeItemsSelected(OptimizedTreeController.GetAncestorsWithAllChildrenSelected(items, selectedItems), true);
		}

		private void SetOptimizedTreeItemsSelected(IReadOnlyList<ListedItem> items, bool isSelected)
		{
			if (items.Count == 0)
				return;

			isUpdatingOptimizedTreeSelection = true;
			FileList.SelectionChanged -= FileList_SelectionChanged;
			var selectedItems = FileList.SelectedItems.OfType<ListedItem>().ToHashSet();
			var selectionChanged = false;

			try
			{
				foreach (var item in items)
				{
					if (isSelected && selectedItems.Add(item))
					{
						FileList.SelectedItems.Add(item);
						SetCheckboxSelectionState(item);
						selectionChanged = true;
					}
					else if (!isSelected && selectedItems.Remove(item))
					{
						FileList.SelectedItems.Remove(item);
						SetCheckboxSelectionState(item);
						selectionChanged = true;
					}
				}
			}
			finally
			{
				FileList.SelectionChanged += FileList_SelectionChanged;
				isUpdatingOptimizedTreeSelection = false;
			}

			if (selectionChanged)
				FileList_SelectionChanged(FileList, null);
		}

		override public void StartRenameItem()
		{
			StartRenameItem("ItemNameTextBox");

			if (FileList.ContainerFromItem(RenamingItem) is not ListViewItem listViewItem)
				return;

			var textBox = listViewItem.FindDescendant("ItemNameTextBox") as TextBox;
			if (textBox is null || textBox.FindParent<Grid>() is null)
				return;

			Grid.SetColumnSpan(textBox.FindParent<Grid>(), 8);
		}

		private void ItemNameTextBox_BeforeTextChanging(TextBox textBox, TextBoxBeforeTextChangingEventArgs args)
		{
			if (IsRenamingItem)
			{
				_ = ValidateItemNameInputTextAsync(textBox, args, (showError) =>
				{
					FileNameTeachingTip.Visibility = showError ? Visibility.Visible : Visibility.Collapsed;
					FileNameTeachingTip.IsOpen = showError;
				});
			}
		}

		protected override void EndRename(TextBox textBox)
		{
			if (textBox is not null && textBox.FindParent<Grid>() is FrameworkElement parent)
				Grid.SetColumnSpan(parent, 1);

			ListViewItem? listViewItem = FileList.ContainerFromItem(RenamingItem) as ListViewItem;

			if (textBox is null || listViewItem is null)
			{
				// Navigating away, do nothing
			}
			else
			{
				TextBlock? textBlock = listViewItem.FindDescendant("ItemName") as TextBlock;
				textBox.Visibility = Visibility.Collapsed;
				textBlock!.Visibility = Visibility.Visible;
			}

			// Unsubscribe from events
			if (textBox is not null)
			{
				textBox!.LostFocus -= RenameTextBox_LostFocus;
				textBox.KeyDown -= RenameTextBox_KeyDown;
			}

			FileNameTeachingTip.IsOpen = false;
			IsRenamingItem = false;

			// Re-focus selected list item
			listViewItem?.Focus(FocusState.Programmatic);
		}

		protected override async void FileList_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
		{
			if (ParentShellPageInstance is null || IsRenamingItem)
				return;

			var ctrlPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
			var shiftPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
			var focusedElement = (FrameworkElement)FocusManager.GetFocusedElement(MainWindow.Instance.Content.XamlRoot);
			var isHeaderFocused = DependencyObjectHelpers.FindParent<DataGridHeader>(focusedElement) is not null;
			var isFooterFocused = focusedElement is HyperlinkButton;

			if (ctrlPressed && e.Key is VirtualKey.A)
			{
				e.Handled = true;

				var commands = Ioc.Default.GetRequiredService<ICommandManager>();
				var hotKey = new HotKey(Keys.A, KeyModifiers.Ctrl);

				await commands[hotKey].ExecuteAsync();
			}
			else if (e.Key == VirtualKey.Enter && !e.KeyStatus.IsMenuKeyDown)
			{
				e.Handled = true;

				if (ctrlPressed && !shiftPressed)
				{
					var folders = SelectedItems?.Where(file => file.PrimaryItemAttribute == StorageItemTypes.Folder);
					if (folders?.Any() ?? false)
					{
						foreach (ListedItem folder in folders)
							await NavigationHelpers.OpenPathInNewTab(folder.ItemPath);
					}
				}
				else if (ctrlPressed && shiftPressed)
				{
					var selectedFolders = SelectedItems?.Where(item => item.PrimaryItemAttribute == StorageItemTypes.Folder);
					if (selectedFolders?.Count() == 1)
					{
						NavigationHelpers.OpenInSecondaryPane(ParentShellPageInstance, selectedFolders.First());
					}
				}
				else if (!ctrlPressed && !shiftPressed)
				{
					if (SelectedItems?.Any() ?? false)
					{
						foreach (var selectedItem in SelectedItems)
							await OpenItem(selectedItem);
					}
				}
			}
			else if (e.Key == VirtualKey.Enter && e.KeyStatus.IsMenuKeyDown)
			{
				FilePropertiesHelpers.OpenPropertiesWindow(ParentShellPageInstance);
				e.Handled = true;
			}
			else if (e.Key == VirtualKey.Space)
			{
				e.Handled = true;
			}
			else if (!ctrlPressed && !shiftPressed && !e.KeyStatus.IsMenuKeyDown && e.Key == VirtualKey.Right)
			{
				e.Handled = await TryHandleTreeRightKeyAsync();
			}
			else if (!ctrlPressed && !shiftPressed && !e.KeyStatus.IsMenuKeyDown && e.Key == VirtualKey.Left)
			{
				e.Handled = TryHandleTreeLeftKey();
			}
			else if (e.KeyStatus.IsMenuKeyDown && (e.Key == VirtualKey.Left || e.Key == VirtualKey.Right || e.Key == VirtualKey.Up))
			{
				// Unfocus the GridView so keyboard shortcut can be handled
				Focus(FocusState.Pointer);
			}
			else if (e.KeyStatus.IsMenuKeyDown && shiftPressed && e.Key == VirtualKey.Add)
			{
				// Unfocus the ListView so keyboard shortcut can be handled (alt + shift + "+")
				Focus(FocusState.Pointer);
			}
			else if (e.Key == VirtualKey.Down)
			{
				// Focus the first item in the file list if Header header has focus,
				// or if there is only one item in the file list (#13774)
				if (isHeaderFocused || FileList.Items.Count == 1)
				{
					var selectIndex = FileList.SelectedIndex < 0 ? 0 : FileList.SelectedIndex;
					if (FileList.ContainerFromIndex(selectIndex) is ListViewItem item)
					{
						// Focus selected list item or first item
						item.Focus(FocusState.Programmatic);
						if (!IsItemSelected)
							FileList.SelectedIndex = 0;
						e.Handled = true;
					}
				}
			}
		}

		private void TreeExpander_Tapped(object sender, TappedRoutedEventArgs e)
		{
			e.Handled = true;
		}

		private void TreeExpander_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
		{
			e.Handled = true;
		}

		private async void TreeExpander_Click(object sender, RoutedEventArgs e)
		{
			if ((sender as FrameworkElement)?.DataContext is ListedItem item)
				await ToggleTreeNodeAsync(item);
		}

		private async Task ToggleTreeNodeAsync(ListedItem item)
		{
			if (IsOptimizedTreeProjectionEnabled)
			{
				await ToggleOptimizedTreeNodeAsync(item);
				return;
			}

			if (item.IsTreeExpanded)
				CollapseTreeNode(item);
			else
				await ExpandTreeNodeAsync(item);
		}

		private async Task ToggleOptimizedTreeNodeAsync(ListedItem item)
		{
			if (item.IsTreeExpanded)
				CollapseOptimizedTreeNode(item);
			else
				await ExpandOptimizedTreeNodeAsync(item);
		}

		private async Task ExpandOptimizedTreeNodeAsync(ListedItem item, CancellationToken cancellationToken = default)
		{
			if (ParentShellPageInstance is null || CollectionViewSource.IsSourceGrouped)
				return;

			try
			{
				var insertedItems = await OptimizedTreeController.ExpandAsync(item, async (folder, token) => await EnumerateTreeChildrenAsync(folder, token, false), cancellationToken);
				if (FileList.SelectedItems.Contains(item))
					SetOptimizedTreeItemsSelected(insertedItems, true);
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Error expanding optimized tree folder.");
			}
		}

		private void CollapseOptimizedTreeNode(ListedItem item)
		{
			var removedItems = OptimizedTreeController.Collapse(item);
			SetOptimizedTreeItemsSelected(removedItems, false);
		}

		private async Task ExpandTreeNodeAsync(ListedItem item)
		{
			if (ParentShellPageInstance is null ||
				CollectionViewSource.IsSourceGrouped ||
				item.IsTreeExpanded ||
				item.IsTreeLoading ||
				!item.IsExpandableTreeFolder)
			{
				return;
			}

			var visibleItems = ParentShellPageInstance.ShellViewModel.FilesAndFolders;
			var insertIndex = visibleItems.IndexOf(item);
			if (insertIndex < 0)
				return;

			var cancellationTokenSource = new CancellationTokenSource();
			treeLoadCancellations[item] = cancellationTokenSource;
			item.IsTreeLoading = true;

			try
			{
				var children = await EnumerateTreeChildrenAsync(item, cancellationTokenSource.Token);
				cancellationTokenSource.Token.ThrowIfCancellationRequested();

				if (children.Count == 0)
				{
					item.ContainsFilesOrFolders = false;
					item.IsTreeKnownEmpty = true;
					item.IsTreeExpanded = false;
					return;
				}

				var childDepth = item.TreeDepth + 1;
				foreach (var child in children)
					child.SetTreeNodeState(childDepth, false, false, false, false);

				item.IsTreeExpanded = true;
				await InsertTreeChildrenAsync(visibleItems, insertIndex + 1, children, cancellationTokenSource.Token);
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Error expanding tree folder.");
			}
			finally
			{
				item.IsTreeLoading = false;
				if (treeLoadCancellations.TryGetValue(item, out var registeredCts) && registeredCts == cancellationTokenSource)
					treeLoadCancellations.Remove(item);

				cancellationTokenSource.Dispose();
			}
		}

		private async Task<List<ListedItem>> EnumerateTreeChildrenAsync(ListedItem item, CancellationToken cancellationToken, bool preloadIcons = true)
		{
			if (ParentShellPageInstance is null)
				return [];

			var sortOption = FolderSettings.DirectorySortOption;
			var sortDirection = FolderSettings.DirectorySortDirection;
			var sortDirectoriesAlongsideFiles = FolderSettings.SortDirectoriesAlongsideFiles;
			var sortFilesFirst = FolderSettings.SortFilesFirst;

			if (!preloadIcons &&
				await TryEnumerateTreeChildrenWithWin32Async(item.ItemPath, sortOption, sortDirection, sortDirectoriesAlongsideFiles, sortFilesFirst, cancellationToken) is { } win32Children)
			{
				return win32Children;
			}

			var folderResult = await ParentShellPageInstance.ShellViewModel.GetFolderWithPathFromPathAsync(item.ItemPath, cancellationToken);
			if (!folderResult || folderResult.Result?.Item is null)
				return [];

			var children = await UniversalStorageEnumerator.ListEntries(
				folderResult.Result.Item,
				folderResult.Result,
				cancellationToken,
				-1,
				intermediateAction: null,
				preloadIcons: preloadIcons);

			if (!preloadIcons)
				return await SortTreeChildrenAsync(children, sortOption, sortDirection, sortDirectoriesAlongsideFiles, sortFilesFirst, cancellationToken);

			return SortingHelper.OrderFileList(
				children,
				sortOption,
				sortDirection,
				sortDirectoriesAlongsideFiles,
				sortFilesFirst).ToList();
		}

		private async Task<List<ListedItem>?> TryEnumerateTreeChildrenWithWin32Async(
			string path,
			SortOption sortOption,
			SortDirection sortDirection,
			bool sortDirectoriesAlongsideFiles,
			bool sortFilesFirst,
			CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(path))
				return null;

			try
			{
				var children = await Task.Run(async () =>
				{
					var findInfoLevel = Win32PInvoke.FINDEX_INFO_LEVELS.FindExInfoBasic;
					var additionalFlags = Win32PInvoke.FIND_FIRST_EX_LARGE_FETCH;
					var hFile = Win32PInvoke.FindFirstFileExFromApp(
						path + Path.DirectorySeparatorChar + "*.*",
						findInfoLevel,
						out Win32PInvoke.WIN32_FIND_DATA findData,
						Win32PInvoke.FINDEX_SEARCH_OPS.FindExSearchNameMatch,
						IntPtr.Zero,
						additionalFlags);

					if (hFile == IntPtr.Zero || hFile.ToInt64() == -1)
						return null;

					var children = await Win32StorageEnumerator.ListEntries(
						path,
						hFile,
						findData,
						cancellationToken,
						-1,
						intermediateAction: null,
						preloadIcons: false);

					cancellationToken.ThrowIfCancellationRequested();

					var sortedChildren = SortingHelper.OrderFileList(
						children,
						sortOption,
						sortDirection,
						sortDirectoriesAlongsideFiles,
						sortFilesFirst).ToList();

					cancellationToken.ThrowIfCancellationRequested();

					return sortedChildren;
				}, cancellationToken);

				if (children is null)
					return null;

				return children;
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Error enumerating optimized tree folder with Win32.");
				return null;
			}
		}

		private static Task<List<ListedItem>> SortTreeChildrenAsync(
			List<ListedItem> children,
			SortOption sortOption,
			SortDirection sortDirection,
			bool sortDirectoriesAlongsideFiles,
			bool sortFilesFirst,
			CancellationToken cancellationToken)
			=> Task.Run(() =>
			{
				cancellationToken.ThrowIfCancellationRequested();

				var sortedChildren = SortingHelper.OrderFileList(
					children,
					sortOption,
					sortDirection,
					sortDirectoriesAlongsideFiles,
					sortFilesFirst).ToList();

				cancellationToken.ThrowIfCancellationRequested();

				return sortedChildren;
			}, cancellationToken);

		private async Task InsertTreeChildrenAsync(BulkConcurrentObservableCollection<ListedItem> visibleItems, int insertIndex, List<ListedItem> children, CancellationToken cancellationToken)
		{
			for (int i = 0; i < children.Count; i++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				visibleItems.Insert(insertIndex + i, children[i]);

				if (i > 0 && i % TREE_INSERT_CHUNK_SIZE == 0)
				{
					await Task.Delay(1);
					cancellationToken.ThrowIfCancellationRequested();
				}
			}
		}

		private void CollapseTreeNode(ListedItem item)
		{
			if (ParentShellPageInstance is null)
				return;

			if (treeLoadCancellations.Remove(item, out var cancellationTokenSource))
			{
				cancellationTokenSource.Cancel();
				cancellationTokenSource.Dispose();
			}

			item.IsTreeExpanded = false;
			item.IsTreeLoading = false;

			var visibleItems = ParentShellPageInstance.ShellViewModel.FilesAndFolders;
			var parentIndex = visibleItems.IndexOf(item);
			if (parentIndex < 0)
				return;

			var startIndex = parentIndex + 1;
			var removeCount = 0;
			while (startIndex + removeCount < visibleItems.Count &&
				visibleItems[startIndex + removeCount].TreeDepth > item.TreeDepth)
			{
				var descendant = visibleItems[startIndex + removeCount];
				descendant.IsTreeExpanded = false;
				descendant.IsTreeLoading = false;
				removeCount++;
			}

			if (removeCount == 0)
				return;

			var removedItems = visibleItems.Skip(startIndex).Take(removeCount).ToList();
			foreach (var removedItem in removedItems)
				FileList.SelectedItems.Remove(removedItem);

			for (int i = 0; i < removeCount; i++)
				visibleItems.RemoveAt(startIndex);
		}

		private async Task<bool> TryHandleTreeRightKeyAsync()
		{
			if (FileList.SelectedItem is not ListedItem item || !item.IsExpandableTreeFolder)
				return false;

			if (IsOptimizedTreeProjectionEnabled)
				return await TryHandleOptimizedTreeRightKeyAsync(item);

			if (!item.IsTreeExpanded)
			{
				await ExpandTreeNodeAsync(item);
				return true;
			}

			var visibleItems = ParentShellPageInstance?.ShellViewModel.FilesAndFolders;
			var itemIndex = visibleItems?.IndexOf(item) ?? -1;
			if (visibleItems is not null &&
				itemIndex >= 0 &&
				itemIndex + 1 < visibleItems.Count &&
				visibleItems[itemIndex + 1].TreeDepth > item.TreeDepth)
			{
				SelectTreeItem(visibleItems[itemIndex + 1]);
			}

			return true;
		}

		private async Task<bool> TryHandleOptimizedTreeRightKeyAsync(ListedItem item)
		{
			if (!item.IsTreeExpanded)
			{
				await ExpandOptimizedTreeNodeAsync(item);
				return true;
			}

			if (OptimizedTreeController.TryGetNextVisibleDescendant(item, out var descendant))
				SelectTreeItem(descendant);

			return true;
		}

		private bool TryHandleTreeLeftKey()
		{
			if (FileList.SelectedItem is not ListedItem item)
				return false;

			if (IsOptimizedTreeProjectionEnabled)
				return TryHandleOptimizedTreeLeftKey(item);

			if (item.IsTreeExpanded)
			{
				CollapseTreeNode(item);
				return true;
			}

			var visibleItems = ParentShellPageInstance?.ShellViewModel.FilesAndFolders;
			var itemIndex = visibleItems?.IndexOf(item) ?? -1;
			if (visibleItems is null || itemIndex <= 0 || item.TreeDepth == 0)
				return false;

			for (int i = itemIndex - 1; i >= 0; i--)
			{
				if (visibleItems[i].TreeDepth == item.TreeDepth - 1)
				{
					SelectTreeItem(visibleItems[i]);
					return true;
				}
			}

			return false;
		}

		private bool TryHandleOptimizedTreeLeftKey(ListedItem item)
		{
			if (item.IsTreeExpanded)
			{
				CollapseOptimizedTreeNode(item);
				return true;
			}

			if (OptimizedTreeController.TryGetParent(item, out var parent))
			{
				SelectTreeItem(parent);
				return true;
			}

			return false;
		}

		private void SelectTreeItem(ListedItem item)
		{
			FileList.SelectedItems.Clear();
			FileList.SelectedItems.Add(item);
			FileList.ScrollIntoView(item);

			if (FileList.ContainerFromItem(item) is ListViewItem listViewItem)
				listViewItem.Focus(FocusState.Keyboard);
		}

		protected override bool CanGetItemFromElement(object element)
			=> element is ListViewItem;

		private async Task ReloadItemIconsAsync()
		{
			if (ParentShellPageInstance is null)
				return;

			ParentShellPageInstance.ShellViewModel.CancelExtendedPropertiesLoading();
			var filesAndFolders = ParentShellPageInstance.ShellViewModel.FilesAndFolders.ToList();

			await Task.WhenAll(filesAndFolders.Select(listedItem =>
			{
				listedItem.ItemPropertiesInitialized = false;
				if (FileList.ContainerFromItem(listedItem) is not null)
					return ParentShellPageInstance.ShellViewModel.LoadExtendedItemPropertiesAsync(listedItem);
				else
					return Task.CompletedTask;
			}));

			if (ParentShellPageInstance.ShellViewModel.EnabledGitProperties is not GitProperties.None)
			{
				await Task.WhenAll(filesAndFolders.Select(item =>
				{
					if (item is IGitItem gitItem)
						return ParentShellPageInstance.ShellViewModel.LoadGitPropertiesAsync(gitItem);

					return Task.CompletedTask;
				}));
			}
		}

		private async void FileList_ItemTapped(object sender, TappedRoutedEventArgs e)
		{
			var clickedItem = e.OriginalSource as FrameworkElement;
			var ctrlPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
			var shiftPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
			var item = clickedItem?.DataContext as ListedItem;
			if (item is null)
			{
				if (IsRenamingItem && RenamingItem is not null)
				{
					ListViewItem? listViewItem = FileList.ContainerFromItem(RenamingItem) as ListViewItem;
					if (listViewItem is not null)
					{
						var textBox = listViewItem.FindDescendant("ItemNameTextBox") as TextBox;
						if (textBox is not null)
							await CommitRenameAsync(textBox);
					}
				}
				else
				{
					// Clear selection when clicking empty area via touch
					// https://github.com/files-community/Files/issues/15051
					if (e.PointerDeviceType == PointerDeviceType.Touch)
						ItemManipulationModel.ClearSelection();
				}
				return;
			}

			// Skip code if the control or shift key is pressed or if the user is using multiselect
			if
			(
				ctrlPressed ||
				shiftPressed ||
				clickedItem is Microsoft.UI.Xaml.Shapes.Rectangle
			)
			{
				e.Handled = true;
				return;
			}

			// Check if the setting to open items with a single click is turned on
			if ((item.PrimaryItemAttribute is StorageItemTypes.File && UserSettingsService.FoldersSettingsService.OpenFilesWithSingleClick.ShouldOpenWithSingleClick(e.PointerDeviceType)) ||
				(item.PrimaryItemAttribute is StorageItemTypes.Folder && UserSettingsService.FoldersSettingsService.OpenFoldersWithSingleClick.ShouldOpenWithSingleClick(e.PointerDeviceType)))
			{
				ResetRenameDoubleClick();
				await Commands.OpenItem.ExecuteAsync();
			}
			else
			{
				if (clickedItem is TextBlock && ((TextBlock)clickedItem).Name == "ItemName")
				{
					CheckRenameDoubleClick(clickedItem.DataContext);
				}
				else if (IsRenamingItem && RenamingItem is not null)
				{
					ListViewItem? listViewItem = FileList.ContainerFromItem(RenamingItem) as ListViewItem;
					if (listViewItem is not null)
					{
						var textBox = listViewItem.FindDescendant("ItemNameTextBox") as TextBox;
						if (textBox is not null)
							await CommitRenameAsync(textBox);
					}
				}
			}
		}

		private async Task OpenItem(ListedItem item)
		{
			var itemType = item.PrimaryItemAttribute == StorageItemTypes.Folder ? FilesystemItemType.Directory : FilesystemItemType.File;
			await NavigationHelpers.OpenPath(item.ItemPath, ParentShellPageInstance, itemType);
		}

		private async void FileList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
		{
			// Skip opening selected items if the double tap doesn't capture an item
			var originalElement = e.OriginalSource as FrameworkElement;
			if (originalElement is not null && DependencyObjectHelpers.FindParent<Button>(originalElement) is { Name: "TreeExpanderButton" })
			{
				e.Handled = true;
				return;
			}

			var dataContext = originalElement?.DataContext;

			// Try to get the item from DataContext or from sender (ListView)
			ListedItem? item = dataContext as ListedItem;
			if (item == null && sender is ListView listView && listView.SelectedItem is ListedItem selectedItem)
				item = selectedItem;

			if (item != null && item.PrimaryItemAttribute == StorageItemTypes.File && !UserSettingsService.FoldersSettingsService.OpenFilesWithSingleClick.ShouldOpenWithSingleClick(e.PointerDeviceType))
				await OpenItem(item);
			else if (item != null && item.PrimaryItemAttribute == StorageItemTypes.Folder && !UserSettingsService.FoldersSettingsService.OpenFoldersWithSingleClick.ShouldOpenWithSingleClick(e.PointerDeviceType))
				await OpenItem(item);
			else if (item == null && UserSettingsService.FoldersSettingsService.DoubleClickToGoUp)
				await Commands.NavigateUp.ExecuteAsync();

			ResetRenameDoubleClick();
		}

		private void StackPanel_Loaded(object sender, RoutedEventArgs e)
		{
			// This is the best way I could find to set the context flyout, as doing it in the styles isn't possible
			// because you can't use bindings in the setters
			DependencyObject item = VisualTreeHelper.GetParent(sender as StackPanel);
			while (item is not ListViewItem)
				item = VisualTreeHelper.GetParent(item);
			if (item is ListViewItem itemContainer)
				itemContainer.ContextFlyout = ItemContextMenuFlyout;

			if (sender is StackPanel stackPanel)
				ApplyDetailsColumnOrder(stackPanel);
		}

		private void Grid_PointerPressed(object sender, PointerRoutedEventArgs e)
		{
			// This prevents the drag selection rectangle from appearing when resizing the columns
			e.Handled = true;
		}

		private void GridSplitter_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
		{
			UpdateColumnLayout();
		}

		private void GridSplitter_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
		{
			if (e.Key == VirtualKey.Left || e.Key == VirtualKey.Right)
			{
				UpdateColumnLayout();
				FolderSettings.ColumnsViewModel = ColumnsViewModel;
			}
		}

		private void UpdateColumnLayout()
		{
			ColumnsViewModel.IconColumn.UserLength = Column2.Width;
			ColumnsViewModel.NameColumn.UserLength = Column3.Width;

			// Git
			ColumnsViewModel.GitStatusColumn.UserLength = GitStatusColumnDefinition.Width;
			ColumnsViewModel.GitLastCommitDateColumn.UserLength = GitLastCommitDateColumnDefinition.Width;
			ColumnsViewModel.GitLastCommitMessageColumn.UserLength = GitLastCommitMessageColumnDefinition.Width;
			ColumnsViewModel.GitCommitAuthorColumn.UserLength = GitCommitAuthorColumnDefinition.Width;
			ColumnsViewModel.GitLastCommitShaColumn.UserLength = GitLastCommitShaColumnDefinition.Width;

			ColumnsViewModel.TagColumn.UserLength = Column4.Width;
			ColumnsViewModel.PathColumn.UserLength = Column5.Width;
			ColumnsViewModel.OriginalPathColumn.UserLength = Column6.Width;
			ColumnsViewModel.DateDeletedColumn.UserLength = Column7.Width;
			ColumnsViewModel.DateModifiedColumn.UserLength = Column8.Width;
			ColumnsViewModel.DateCreatedColumn.UserLength = Column9.Width;
			ColumnsViewModel.ItemTypeColumn.UserLength = Column10.Width;
			ColumnsViewModel.SizeColumn.UserLength = Column11.Width;
			ColumnsViewModel.StatusColumn.UserLength = Column12.Width;
		}

		private void RootGrid_SizeChanged(object? sender, SizeChangedEventArgs? e)
		{
			MaxWidthForRenameTextbox = Math.Max(0, RootGrid.ActualWidth - 80);
		}

		private void GridSplitter_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
		{
			this.ChangeCursor(InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
		}

		private void GridSplitter_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
		{
			FolderSettings.ColumnsViewModel = ColumnsViewModel;
			this.ChangeCursor(InputSystemCursor.Create(InputSystemCursorShape.Arrow));
		}

		private void GridSplitter_Loaded(object sender, RoutedEventArgs e)
		{
			(sender as UIElement)?.ChangeCursor(InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
		}

		private void ToggleMenuFlyoutItem_Click(object sender, RoutedEventArgs e)
		{
			FolderSettings.ColumnsViewModel = ColumnsViewModel;
			ParentShellPageInstance.ShellViewModel.EnabledGitProperties = GetEnabledGitProperties(ColumnsViewModel);
		}

		private void GridSplitter_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
		{
			var columnId = GetColumnId(sender as Files.App.Controls.GridSplitter);
			if (columnId is not null)
				ResizeColumnToFit(columnId);

			e.Handled = true;
		}

		private void SizeAllColumnsToFit_Click(object sender, RoutedEventArgs e)
		{
			// If there aren't items, do not make columns fit
			if (!FileList.Items.Any())
				return;

			// For scalability, just count the # of public `ColumnViewModel` properties in ColumnsViewModel
			int totalColumnCount = ColumnsViewModel.GetType().GetProperties().Count(prop => prop.PropertyType == typeof(DetailsLayoutColumnItem));
			for (int columnIndex = 1; columnIndex <= totalColumnCount; columnIndex++)
				ResizeColumnToFit(columnIndex);
		}

		private void ResizeColumnToFit(int columnToResize)
		{
			var columnId = columnToResize switch
			{
				2 => NAME_COLUMN_ID,
				3 => "GitStatus",
				4 => "GitLastCommitDate",
				5 => "GitLastCommitMessage",
				6 => "GitCommitAuthor",
				7 => "GitLastCommitSha",
				8 => "Tag",
				9 => "Path",
				10 => "OriginalPath",
				11 => "DateDeleted",
				12 => "DateModified",
				13 => "DateCreated",
				14 => "ItemType",
				15 => "Size",
				16 => "Status",
				_ => null,
			};

			if (columnId is not null)
				ResizeColumnToFit(columnId);
		}

		private void ResizeColumnToFit(string columnId)
		{
			if (!FileList.Items.Any())
				return;

			var maxItemLength = columnId switch
			{
				NAME_COLUMN_ID => FileList.Items.Cast<ListedItem>().Select(x => x.Name?.Length ?? 0).Max(),
				"GitLastCommitDate" => FileList.Items.Cast<ListedItem>().Select(x => (x as IGitItem)?.GitLastCommitDateHumanized?.Length ?? 0).Max(),
				"GitLastCommitMessage" => FileList.Items.Cast<ListedItem>().Select(x => (x as IGitItem)?.GitLastCommitMessage?.Length ?? 0).Max(),
				"GitCommitAuthor" => FileList.Items.Cast<ListedItem>().Select(x => (x as IGitItem)?.GitLastCommitAuthor?.Length ?? 0).Max(),
				"GitLastCommitSha" => FileList.Items.Cast<ListedItem>().Select(x => (x as IGitItem)?.GitLastCommitSha?.Length ?? 0).Max(),
				"Tag" => FileList.Items.Cast<ListedItem>().Select(x => x.FileTagsUI?.Sum(x => x?.Name?.Length ?? 0) ?? 0).Max(),
				"Path" => FileList.Items.Cast<ListedItem>().Select(x => x.ItemPath?.Length ?? 0).Max(),
				"OriginalPath" => FileList.Items.Cast<ListedItem>().Select(x => (x as RecycleBinItem)?.ItemOriginalPath?.Length ?? 0).Max(),
				"DateDeleted" => FileList.Items.Cast<ListedItem>().Select(x => (x as RecycleBinItem)?.ItemDateDeleted?.Length ?? 0).Max(),
				"DateModified" => FileList.Items.Cast<ListedItem>().Select(x => x.ItemDateModified?.Length ?? 0).Max(),
				"DateCreated" => FileList.Items.Cast<ListedItem>().Select(x => x.ItemDateCreated?.Length ?? 0).Max(),
				"ItemType" => FileList.Items.Cast<ListedItem>().Select(x => x.ItemType?.Length ?? 0).Max(),
				"Size" => FileList.Items.Cast<ListedItem>().Select(x => x.FileSize?.Length ?? 0).Max(),
				_ => 20 // cloud status column
			};

			// if called programmatically, the column could be hidden
			// in this case, resizing doesn't need to be done at all
			if (maxItemLength == 0)
				return;

			var columnSizeToFit = MeasureColumnEstimate(columnId, 5, maxItemLength);

			if (columnSizeToFit > 1)
			{
				var column = columnId switch
				{
					NAME_COLUMN_ID => ColumnsViewModel.NameColumn,
					"GitStatus" => ColumnsViewModel.GitStatusColumn,
					"GitLastCommitDate" => ColumnsViewModel.GitLastCommitDateColumn,
					"GitLastCommitMessage" => ColumnsViewModel.GitLastCommitMessageColumn,
					"GitCommitAuthor" => ColumnsViewModel.GitCommitAuthorColumn,
					"GitLastCommitSha" => ColumnsViewModel.GitLastCommitShaColumn,
					"Tag" => ColumnsViewModel.TagColumn,
					"Path" => ColumnsViewModel.PathColumn,
					"OriginalPath" => ColumnsViewModel.OriginalPathColumn,
					"DateDeleted" => ColumnsViewModel.DateDeletedColumn,
					"DateModified" => ColumnsViewModel.DateModifiedColumn,
					"DateCreated" => ColumnsViewModel.DateCreatedColumn,
					"ItemType" => ColumnsViewModel.ItemTypeColumn,
					"Size" => ColumnsViewModel.SizeColumn,
					_ => ColumnsViewModel.StatusColumn
				};

				if (columnId == NAME_COLUMN_ID)
					columnSizeToFit += 20;

				var minFitLength = Math.Max(columnSizeToFit, column.NormalMinLength);
				var maxFitLength = Math.Min(minFitLength + 36, column.NormalMaxLength); // 36 to account for SortIcon & padding

				column.UserLength = new GridLength(maxFitLength, GridUnitType.Pixel);
			}

			FolderSettings.ColumnsViewModel = ColumnsViewModel;
		}

		private string? GetColumnId(Files.App.Controls.GridSplitter? splitter)
		{
			if (splitter is null)
				return null;

			if (splitter == NameColumnHeaderGridSplitter)
				return NAME_COLUMN_ID;

			return detailsColumns?.FirstOrDefault(x => x.Value.Splitter == splitter).Key;
		}

		private double MeasureColumnEstimate(string columnId, int measureItemsCount, int maxItemLength)
		{
			if (columnId == "Status")
				return maxItemLength;

			if (columnId == "Tag")
				return MeasureTagColumnEstimate(columnId);

			return MeasureTextColumnEstimate(columnId, measureItemsCount, maxItemLength);
		}

		private double MeasureTagColumnEstimate(string columnId)
		{
			var grids = DependencyObjectHelpers
				.FindChildren<Grid>(FileList.ItemsPanelRoot)
				.Where(grid => IsCorrectColumn(grid, columnId));

			// Get the list of stack panels with the most letters
			var stackPanels = grids
				.Select(DependencyObjectHelpers.FindChildren<StackPanel>)
				.OrderByDescending(sps => sps.Select(sp => DependencyObjectHelpers.FindChildren<TextBlock>(sp).Select(tb => tb.Text.Length).Sum()).Sum())
				.First()
				.ToArray();

			var mesuredSize = stackPanels.Select(x =>
			{
				x.Measure(new Size(Double.PositiveInfinity, Double.PositiveInfinity));

				return x.DesiredSize.Width;
			}).Sum();

			if (stackPanels.Length >= 2)
				mesuredSize += 4 * (stackPanels.Length - 1); // The spacing between the tags

			return mesuredSize;
		}

		private double MeasureTextColumnEstimate(string columnId, int measureItemsCount, int maxItemLength)
		{
			var tbs = DependencyObjectHelpers
				.FindChildren<TextBlock>(FileList.ItemsPanelRoot)
				.Where(tb => IsCorrectColumn(tb, columnId));

			// heuristic: usually, text with more letters are wider than shorter text with wider letters
			// with this, we can calculate avg width using longest text(s) to avoid overshooting the width
			var widthPerLetter = tbs
				.OrderByDescending(x => x.Text.Length)
				.Where(tb => !string.IsNullOrEmpty(tb.Text))
				.Take(measureItemsCount)
				.Select(tb =>
				{
					var sampleTb = new TextBlock { Text = tb.Text, FontSize = tb.FontSize, FontFamily = tb.FontFamily };
					sampleTb.Measure(new Size(Double.PositiveInfinity, Double.PositiveInfinity));

					return sampleTb.DesiredSize.Width / Math.Max(1, tb.Text.Length);
				});

			if (!widthPerLetter.Any())
				return 0;

			// Take weighted avg between mean and max since width is an estimate
			var weightedAvg = (widthPerLetter.Average() + widthPerLetter.Max()) / 2;
			return weightedAvg * maxItemLength;
		}

		private bool IsCorrectColumn(FrameworkElement element, string columnId)
		{
			string? columnIdFromName = element.Name switch
			{
				"ItemName" => NAME_COLUMN_ID,
				"ItemGitStatusTextBlock" => "GitStatus",
				"ItemGitLastCommitDateTextBlock" => "GitLastCommitDate",
				"ItemGitLastCommitMessageTextBlock" => "GitLastCommitMessage",
				"ItemGitCommitAuthorTextBlock" => "GitCommitAuthor",
				"ItemGitLastCommitShaTextBlock" => "GitLastCommitSha",
				"ItemTagGrid" => "Tag",
				"ItemPath" => "Path",
				"ItemOriginalPath" => "OriginalPath",
				"ItemDateDeleted" => "DateDeleted",
				"ItemDateModified" => "DateModified",
				"ItemDateCreated" => "DateCreated",
				"ItemType" => "ItemType",
				"ItemSize" => "Size",
				"ItemStatus" => "Status",
				_ => null,
			};

			return columnIdFromName == columnId;
		}

		private void FileList_Loaded(object sender, RoutedEventArgs e)
		{
			ContentScroller = FileList.FindDescendant<ScrollViewer>(x => x.Name == "ScrollViewer");
			const double OffsetCorrection = 88; // HeaderGrid (40) + ListViewHeaderItem (44 + 4 margin)

			RootGridZoom.ViewChangeStarted += (_, args) =>
			{
				var scroller = ContentScroller;
				if (args.IsSourceZoomedInView || scroller is null)
					return;
				void OnZoomScrolled(object? s, ScrollViewerViewChangedEventArgs ve)
				{
					scroller.ViewChanged -= OnZoomScrolled; 
					scroller.ChangeView(0, Math.Max(0, scroller.VerticalOffset - OffsetCorrection), null, true);
				}
				scroller.ViewChanged += OnZoomScrolled;
			};
		}

		private void SetDetailsColumnsAsDefault_Click(object sender, RoutedEventArgs e)
		{
			LayoutPreferencesManager.SetDefaultLayoutPreferences(ColumnsViewModel);
		}

		private void ItemSelected_Checked(object sender, RoutedEventArgs e)
		{
			if (sender is CheckBox checkBox && checkBox.DataContext is ListedItem item && !FileList.SelectedItems.Contains(item))
				FileList.SelectedItems.Add(item);
		}

		private void ItemSelected_Unchecked(object sender, RoutedEventArgs e)
		{
			if (sender is not CheckBox checkBox)
				return;

			if (checkBox.DataContext is ListedItem item && FileList.SelectedItems.Contains(item))
				FileList.SelectedItems.Remove(item);

			// Workaround for #17298
			checkBox.IsTabStop = false;
			checkBox.IsEnabled = false;
			checkBox.IsEnabled = true;
			checkBox.IsTabStop = true;
			FileList.Focus(FocusState.Programmatic);
		}

		private new void FileList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
		{
			var selectionCheckbox = args.ItemContainer.FindDescendant("SelectionCheckbox")!;

			selectionCheckbox.PointerEntered -= SelectionCheckbox_PointerEntered;
			selectionCheckbox.PointerExited -= SelectionCheckbox_PointerExited;
			selectionCheckbox.PointerCanceled -= SelectionCheckbox_PointerCanceled;

			base.FileList_ContainerContentChanging(sender, args);
			SetCheckboxSelectionState(args.Item, args.ItemContainer as ListViewItem);
			QueueTreeFolderEmptyProbe(args.Item as ListedItem);

			selectionCheckbox.PointerEntered += SelectionCheckbox_PointerEntered;
			selectionCheckbox.PointerExited += SelectionCheckbox_PointerExited;
			selectionCheckbox.PointerCanceled += SelectionCheckbox_PointerCanceled;
		}

		private void QueueTreeFolderEmptyProbe(ListedItem? item)
		{
			if (IsOptimizedTreeProjectionEnabled)
				return;

			if (item is null ||
				item.TreeDepth > 0 ||
				!item.IsExpandableTreeFolder ||
				item.IsTreeExpanded ||
				string.IsNullOrWhiteSpace(item.ItemPath) ||
				!treeFolderContentProbes.Add(item.ItemPath))
			{
				return;
			}

			var probePath = item.ItemPath;
			_ = DispatcherQueue.EnqueueOrInvokeAsync(async () =>
			{
				await treeFolderContentProbeThrottle.WaitAsync();

				try
				{
					var containsItems = await Task.Run(() => FolderHelpers.CheckForFilesFolders(probePath));
					if (!treeFolderContentProbes.Remove(probePath))
						return;

					if (item.IsTreeExpanded)
						return;

					if (!containsItems)
					{
						item.ContainsFilesOrFolders = false;
						item.IsTreeKnownEmpty = true;
					}
				}
				catch (Exception ex)
				{
					treeFolderContentProbes.Remove(probePath);
					App.Logger.LogWarning(ex, "Error checking tree folder contents.");
				}
				finally
				{
					treeFolderContentProbeThrottle.Release();
				}
			});
		}

		private void SetCheckboxSelectionState(object item, ListViewItem? lviContainer = null)
		{
			var container = lviContainer ?? FileList.ContainerFromItem(item) as ListViewItem;
			if (container is not null)
			{
				var checkbox = container.FindDescendant("SelectionCheckbox") as CheckBox;
				if (checkbox is not null)
				{
					// Temporarily disable events to avoid selecting wrong items
					checkbox.Checked -= ItemSelected_Checked;
					checkbox.Unchecked -= ItemSelected_Unchecked;

					checkbox.IsChecked = FileList.SelectedItems.Contains(item);

					checkbox.Checked += ItemSelected_Checked;
					checkbox.Unchecked += ItemSelected_Unchecked;
				}
				UpdateCheckboxVisibility(container, checkbox?.IsPointerOver ?? false);
			}
		}

		private void TagItem_Tapped(object sender, TappedRoutedEventArgs e)
		{
			var tagName = ((sender as StackPanel)?.Children[TAG_TEXT_BLOCK] as TextBlock)?.Text;
			if (tagName is null)
				return;

			ParentShellPageInstance?.SubmitSearch(FolderSearch.FormatTagQuery(tagName));
		}

		private void FileTag_PointerEntered(object sender, PointerRoutedEventArgs e)
		{
			VisualStateManager.GoToState((UserControl)sender, "PointerOver", true);
		}

		private void FileTag_PointerExited(object sender, PointerRoutedEventArgs e)
		{
			VisualStateManager.GoToState((UserControl)sender, "Normal", true);
		}

		private async void RemoveTagIcon_Tapped(object sender, TappedRoutedEventArgs e)
		{
			var parent = (sender as FontIcon)?.Parent as StackPanel;
			var tagName = (parent?.Children[TAG_TEXT_BLOCK] as TextBlock)?.Text;

			if (tagName is null || parent?.DataContext is not ListedItem item)
				return;

			var tagId = FileTagsSettingsService.GetTagsByName(tagName).FirstOrDefault()?.Uid;

			if (tagId is not null)
			{
				item.FileTags = item.FileTags
					.Except([tagId])
					.ToArray();

				if (ParentShellPageInstance is not null)
					await ParentShellPageInstance.ShellViewModel.RefreshTagGroups();
			}

			e.Handled = true;
		}

		private void SelectionCheckbox_PointerEntered(object sender, PointerRoutedEventArgs e)
		{
			UpdateCheckboxVisibility((sender as FrameworkElement)!.FindAscendant<ListViewItem>()!, true);
		}

		private void SelectionCheckbox_PointerExited(object sender, PointerRoutedEventArgs e)
		{
			UpdateCheckboxVisibility((sender as FrameworkElement)!.FindAscendant<ListViewItem>()!, false);
		}

		private void SelectionCheckbox_PointerCanceled(object sender, PointerRoutedEventArgs e)
		{
			UpdateCheckboxVisibility((sender as FrameworkElement)!.FindAscendant<ListViewItem>()!, false);
		}

		private void UpdateCheckboxVisibility(object sender, bool isPointerOver)
		{
			if (sender is ListViewItem control && control.FindDescendant<UserControl>() is UserControl userControl)
			{
				var showCheckbox = UserSettingsService.FoldersSettingsService.ShowCheckboxesWhenSelectingItems &&
					(control.IsSelected || isPointerOver);

				VisualStateManager.GoToState(userControl, showCheckbox ? "ShowCheckbox" : "HideCheckbox", true);

				if (control.FindDescendant("SelectionCheckbox") is CheckBox checkbox)
					checkbox.Opacity = showCheckbox ? 1 : 0;

				if (control.FindDescendant("IconBox") is FrameworkElement iconBox)
					iconBox.Opacity = showCheckbox ? 0 : (control.DataContext as ListedItem)?.Opacity ?? 1;
			}
		}

		// Workaround for https://github.com/microsoft/microsoft-ui-xaml/issues/170
		private void TextBlock_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs e)
		{
			SetToolTip(sender);
		}

		private void TextBlock_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs e)
		{
			if (sender is TextBlock textBlock)
				SetToolTip(textBlock);
		}

		private void SetToolTip(TextBlock textBlock)
		{
			ToolTipService.SetToolTip(textBlock, textBlock.IsTextTrimmed ? textBlock.Text : null);
		}

		private async void ViewSizeButton_Click(object sender, RoutedEventArgs e)
		{
			if (sender is not FrameworkElement frameworkElement)
				return;

			var item = frameworkElement.Tag as ListedItem ?? frameworkElement.DataContext as ListedItem;
			if (item is null)
				return;

			item.IsCalculatingSize = true;
			var sizeProvider = Ioc.Default.GetRequiredService<Services.SizeProvider.ISizeProvider>();
			var updateTask = Task.Run(() => sizeProvider.UpdateAsync(item.ItemPath, default));

			try
			{
				if (await Task.WhenAny(updateTask, Task.Delay(300)) != updateTask)
					item.ShowCalculatingText = true;
				await updateTask;
			}
			finally
			{
				item.ShowCalculatingText = false;
				item.IsCalculatingSize = false;
			}
		}

		private void FileList_LosingFocus(UIElement sender, LosingFocusEventArgs args)
		{
			// Fixes an issue where clicking an empty space would scroll to the top of the file list
			if (args.NewFocusedElement == FileList)
				args.TryCancel();
		}

		private void FileListHeader_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
		{
			// Fixes an issue where double clicking the column header would navigate back as if clicking on empty space
			e.Handled = true;
		}

		private static GitProperties GetEnabledGitProperties(ColumnsViewModel columnsViewModel)
		{
			var enableStatus = !columnsViewModel.GitStatusColumn.IsHidden && !columnsViewModel.GitStatusColumn.UserCollapsed;
			var enableCommit = !columnsViewModel.GitLastCommitDateColumn.IsHidden && !columnsViewModel.GitLastCommitDateColumn.UserCollapsed
				|| !columnsViewModel.GitLastCommitMessageColumn.IsHidden && !columnsViewModel.GitLastCommitMessageColumn.UserCollapsed
				|| !columnsViewModel.GitCommitAuthorColumn.IsHidden && !columnsViewModel.GitCommitAuthorColumn.UserCollapsed
				|| !columnsViewModel.GitLastCommitShaColumn.IsHidden && !columnsViewModel.GitLastCommitShaColumn.UserCollapsed;
			return (enableStatus, enableCommit) switch
			{
				(true, true) => GitProperties.All,
				(true, false) => GitProperties.Status,
				(false, true) => GitProperties.Commit,
				(false, false) => GitProperties.None
			};
		}

		private sealed record DetailsColumn(
			ColumnDefinition Definition,
			ColumnDefinition SplitterDefinition,
			DataGridHeader Header,
			Files.App.Controls.GridSplitter Splitter,
			string ItemElementName,
			DetailsLayoutColumnItem Column);
	}
}
