// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Dispatching;
using System.Collections.Specialized;

namespace Files.App.ViewModels.Layouts
{
	public sealed class DetailsTreeController
	{
		private const int InsertChunkSize = 100;

		private readonly DispatcherQueue dispatcherQueue;
		private readonly List<DetailsTreeNode> rootNodes = [];
		private readonly Dictionary<ListedItem, DetailsTreeNode> nodesByItem = [];
		private readonly Dictionary<ListedItem, CancellationTokenSource> loadCancellations = [];
		private readonly Dictionary<ListedItem, int> visibleIndexes = [];
		private readonly Dictionary<string, ListedItem> visibleItemsByPath = new(StringComparer.OrdinalIgnoreCase);

		public DetailsTreeController(DispatcherQueue dispatcherQueue)
		{
			this.dispatcherQueue = dispatcherQueue;
		}

		public BulkConcurrentObservableCollection<ListedItem> VisibleItems { get; } = [];

		public IReadOnlyList<ListedItem> Reset(IEnumerable<ListedItem> rootItems)
		{
			CancelAllLoads();
			var removedVisibleDescendants = GetVisibleDescendantItems();
			ResetRootNodes();

			rootNodes.Clear();
			nodesByItem.Clear();
			visibleIndexes.Clear();
			visibleItemsByPath.Clear();

			var visibleItems = rootItems is ICollection<ListedItem> collection
				? new List<ListedItem>(collection.Count)
				: [];

			foreach (var item in rootItems)
			{
				if (item.TreeDepth != 0)
					continue;

				var node = new DetailsTreeNode(item, null);
				rootNodes.Add(node);
				nodesByItem[node.Item] = node;
				visibleIndexes[node.Item] = visibleItems.Count;
				RegisterVisiblePath(node.Item);
				visibleItems.Add(node.Item);
			}

			if (VisibleItems.Count == 0 && visibleItems.Count == 0)
				return removedVisibleDescendants;

			VisibleItems.BeginBulkOperation();
			try
			{
				if (VisibleItems.Count > 0)
					VisibleItems.Clear();

				VisibleItems.AddRange(visibleItems);
			}
			finally
			{
				VisibleItems.EndBulkOperation();
			}

			return removedVisibleDescendants;
		}

		public IReadOnlyList<ListedItem> Clear()
		{
			if (loadCancellations.Count == 0 &&
				nodesByItem.Count == 0 &&
				VisibleItems.Count == 0)
			{
				return [];
			}

			CancelAllLoads();
			var removedVisibleDescendants = GetVisibleDescendantItems();
			ResetRootNodes();

			rootNodes.Clear();
			nodesByItem.Clear();
			visibleIndexes.Clear();
			visibleItemsByPath.Clear();
			if (VisibleItems.Count > 0)
				VisibleItems.Clear();

			return removedVisibleDescendants;
		}

		public async Task<IReadOnlyList<ListedItem>> ExpandAsync(
			ListedItem item,
			Func<ListedItem, CancellationToken, Task<IReadOnlyList<ListedItem>>> loadChildrenAsync,
			CancellationToken cancellationToken = default)
		{
			if (!nodesByItem.TryGetValue(item, out var node) ||
				node.IsExpanded ||
				node.IsLoading ||
				!item.IsExpandableTreeFolder)
			{
				return [];
			}

			if (!TryGetVisibleIndex(item, out var insertIndex))
				return [];

			var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			loadCancellations[item] = linkedCancellation;
			node.IsLoading = true;
			var insertedItems = new List<ListedItem>();
			var insertedCount = 0;

			try
			{
				if (!node.ChildrenLoaded)
				{
					var children = await loadChildrenAsync(item, linkedCancellation.Token);
					linkedCancellation.Token.ThrowIfCancellationRequested();

					if (children.Count == 0)
					{
						item.ContainsFilesOrFolders = false;
						item.IsTreeKnownEmpty = true;
						return [];
					}

					node.ReplaceChildren(children);
					foreach (var child in node.Children)
						RegisterSubtree(child);
				}

				if (!TryGetVisibleIndex(item, out insertIndex))
					return [];

				node.IsExpanded = true;
				node.AppendVisibleDescendantItems(insertedItems);
				insertedCount = await InsertVisibleDescendantsAsync(insertIndex + 1, insertedItems, linkedCancellation.Token);
			}
			catch (OperationCanceledException)
			{
				node.ResetExpansionRecursive();
				if (insertedCount > 0 && TryGetVisibleIndex(item, out var rollbackIndex))
					RemoveVisibleItemsIfContiguous(rollbackIndex + 1, insertedItems, insertedCount);

				return [];
			}
			finally
			{
				node.IsLoading = false;
				if (loadCancellations.TryGetValue(item, out var registeredCts) && registeredCts == linkedCancellation)
					loadCancellations.Remove(item);

				linkedCancellation.Dispose();
			}

			return insertedItems;
		}

		public bool TryApplyRootCollectionChange(NotifyCollectionChangedEventArgs e, out IReadOnlyList<ListedItem> removedItems)
		{
			removedItems = [];

			switch (e.Action)
			{
				case NotifyCollectionChangedAction.Add:
					if (e.NewItems is null)
						return false;

					if (!TryGetRootItems(e.NewItems, out var addedRootItems))
						return false;

					if (!CanInsertRootItems(addedRootItems))
						return false;

					InsertRootItems(e.NewStartingIndex, addedRootItems);
					return true;

				case NotifyCollectionChangedAction.Remove:
					if (e.OldItems is null)
						return false;

					if (!TryGetRootItems(e.OldItems, out var removedRootItems))
						return false;

					if (!TryRemoveRootItems(removedRootItems, out removedItems))
						return false;

					return true;

				case NotifyCollectionChangedAction.Replace:
					if (e.OldItems is null || e.NewItems is null)
						return false;

					if (!TryGetRootItems(e.OldItems, out var replacedOldRootItems) ||
						!TryGetRootItems(e.NewItems, out var replacedNewRootItems))
					{
						return false;
					}

					if (!CanInsertRootItems(replacedNewRootItems, replacedOldRootItems))
						return false;

					if (!TryRemoveRootItems(replacedOldRootItems, out removedItems))
						return false;

					InsertRootItems(e.NewStartingIndex, replacedNewRootItems);
					return true;

				default:
					return false;
			}
		}

		public bool TryGetVisibleItemByPath(string path, out ListedItem item)
		{
			return visibleItemsByPath.TryGetValue(path, out item!);
		}

		public HashSet<string> GetExpandedPaths()
		{
			var expandedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (int i = 0; i < VisibleItems.Count; i++)
			{
				var item = VisibleItems[i];
				if (item.IsTreeExpanded && !string.IsNullOrWhiteSpace(item.ItemPath))
					expandedPaths.Add(item.ItemPath);
			}

			return expandedPaths;
		}

		public IReadOnlyList<ListedItem> Collapse(ListedItem item)
		{
			if (!nodesByItem.TryGetValue(item, out var node))
				return [];

			if (!TryGetVisibleIndex(item, out var itemIndex))
				return [];

			var startIndex = itemIndex + 1;
			var removeCount = 0;
			CancelLoad(node.Item);

			while (startIndex + removeCount < VisibleItems.Count &&
				nodesByItem.TryGetValue(VisibleItems[startIndex + removeCount], out var descendant) &&
				descendant.Depth > node.Depth)
			{
				CancelLoad(descendant.Item);
				removeCount++;
			}

			node.ResetExpansionRecursive();

			return RemoveVisibleRange(startIndex, removeCount);
		}

		public bool TryGetParent(ListedItem item, out ListedItem parent)
		{
			if (nodesByItem.TryGetValue(item, out var node) && node.Parent is not null)
			{
				parent = node.Parent.Item;
				return true;
			}

			parent = null!;
			return false;
		}

		public void AddVisibleAncestors(ListedItem item, List<ListedItem> target, HashSet<ListedItem> queuedItems)
		{
			if (!nodesByItem.TryGetValue(item, out var node))
				return;

			var parent = node.Parent;
			while (parent is not null)
			{
				if (queuedItems.Add(parent.Item))
					target.Add(parent.Item);

				parent = parent.Parent;
			}
		}

		public void AddVisibleDescendants(ListedItem item, List<ListedItem> target, HashSet<ListedItem> queuedItems)
		{
			if (!nodesByItem.TryGetValue(item, out var node))
				return;

			node.AppendVisibleDescendantItems(target, queuedItems);
		}

		public IReadOnlyList<ListedItem> GetAncestorsWithAllChildrenSelected(
			IReadOnlyList<ListedItem> items,
			HashSet<ListedItem> selectedItems)
		{
			if (items.Count == 0)
				return [];

			var ancestorsToSelect = new List<ListedItem>();
			var queuedAncestors = new HashSet<ListedItem>();

			foreach (var item in items)
			{
				if (!nodesByItem.TryGetValue(item, out var node))
					continue;

				var ancestor = node.Parent;
				while (ancestor is not null)
				{
					if (selectedItems.Contains(ancestor.Item))
					{
						ancestor = ancestor.Parent;
						continue;
					}

					if (!AreImmediateChildrenSelected(ancestor, selectedItems))
						break;

					if (queuedAncestors.Add(ancestor.Item))
						ancestorsToSelect.Add(ancestor.Item);

					selectedItems.Add(ancestor.Item);
					ancestor = ancestor.Parent;
				}
			}

			return ancestorsToSelect;
		}

		public bool TryGetNextVisibleDescendant(ListedItem item, out ListedItem descendant)
		{
			descendant = null!;

			if (!nodesByItem.TryGetValue(item, out var node))
				return false;

			if (!TryGetVisibleIndex(item, out var itemIndex) || itemIndex + 1 >= VisibleItems.Count)
				return false;

			var candidate = VisibleItems[itemIndex + 1];
			if (!nodesByItem.TryGetValue(candidate, out var candidateNode) || candidateNode.Depth <= node.Depth)
				return false;

			descendant = candidate;
			return true;
		}

		private async Task<int> InsertVisibleDescendantsAsync(int insertAt, List<ListedItem> items, CancellationToken cancellationToken)
		{
			if (items.Count == 0)
				return 0;

			var insertedCount = 0;
			VisibleItems.BeginBulkOperation();
			try
			{
				for (int i = 0; i < items.Count; i += InsertChunkSize)
				{
					cancellationToken.ThrowIfCancellationRequested();

					var chunkSize = Math.Min(InsertChunkSize, items.Count - i);
					var chunk = new List<ListedItem>(chunkSize);
					for (int j = 0; j < chunkSize; j++)
						chunk.Add(items[i + j]);

					VisibleItems.InsertRange(insertAt + i, chunk);
					insertedCount += chunk.Count;
					for (int j = 0; j < chunk.Count; j++)
					{
						var item = chunk[j];
						visibleIndexes[item] = insertAt + i + j;
						RegisterVisiblePath(item);
					}

					if (i + InsertChunkSize < items.Count)
					{
						await dispatcherQueue.EnqueueOrInvokeAsync(() => { });
						cancellationToken.ThrowIfCancellationRequested();
					}
				}
			}
			finally
			{
				ReindexVisibleItemsFrom(insertAt + insertedCount);
				VisibleItems.EndBulkOperation();
			}

			return insertedCount;
		}

		private static bool TryGetRootItems(System.Collections.IList items, out List<ListedItem> rootItems)
		{
			rootItems = new List<ListedItem>(items.Count);
			foreach (var item in items)
			{
				if (item is not ListedItem { TreeDepth: 0 } listedItem)
					return false;

				rootItems.Add(listedItem);
			}

			return true;
		}

		private bool CanInsertRootItems(IReadOnlyList<ListedItem> rootItems, IReadOnlyList<ListedItem>? replacingItems = null)
		{
			var replacingSet = replacingItems is null ? null : new HashSet<ListedItem>(replacingItems);
			foreach (var item in rootItems)
			{
				if (nodesByItem.ContainsKey(item) && !(replacingSet?.Contains(item) ?? false))
					return false;
			}

			return true;
		}

		private void InsertRootItems(int rootIndex, IReadOnlyList<ListedItem> rootItems)
		{
			if (rootItems.Count == 0)
				return;

			var newRootNodes = new List<DetailsTreeNode>(rootItems.Count);
			foreach (var item in rootItems)
				newRootNodes.Add(new DetailsTreeNode(item, null));

			var insertAt = GetVisibleIndexForRootIndex(rootIndex);
			VisibleItems.BeginBulkOperation();
			try
			{
				VisibleItems.InsertRange(insertAt, rootItems);
				rootNodes.InsertRange(ClampRootIndex(rootIndex), newRootNodes);

				for (int i = 0; i < rootItems.Count; i++)
				{
					var item = rootItems[i];
					nodesByItem[item] = newRootNodes[i];
					visibleIndexes[item] = insertAt + i;
					RegisterVisiblePath(item);
				}

				ReindexVisibleItemsFrom(insertAt + rootItems.Count);
			}
			finally
			{
				VisibleItems.EndBulkOperation();
			}
		}

		private bool TryRemoveRootItems(IReadOnlyList<ListedItem> items, out IReadOnlyList<ListedItem> removedItems)
		{
			var nodes = new List<DetailsTreeNode>(items.Count);
			foreach (var item in items)
			{
				if (!nodesByItem.TryGetValue(item, out var node))
				{
					removedItems = [];
					return false;
				}

				nodes.Add(node);
			}

			var removed = new List<ListedItem>();
			foreach (var node in nodes)
			{
				var removedRange = RemoveVisibleRootSubtree(node);
				removed.AddRange(removedRange);
				rootNodes.Remove(node);
				UnregisterSubtree(node);
			}

			removedItems = removed;
			return true;
		}

		private IReadOnlyList<ListedItem> RemoveVisibleRootSubtree(DetailsTreeNode node)
		{
			if (!TryGetVisibleIndex(node.Item, out var nodeIndex))
				return [];

			var removeCount = 1;
			while (nodeIndex + removeCount < VisibleItems.Count &&
				nodesByItem.TryGetValue(VisibleItems[nodeIndex + removeCount], out var descendant) &&
				descendant.Depth > node.Depth)
			{
				removeCount++;
			}

			node.ResetExpansionRecursive();
			return RemoveVisibleRange(nodeIndex, removeCount);
		}

		private int GetVisibleIndexForRootIndex(int rootIndex)
		{
			if (rootIndex < 0 || rootIndex >= rootNodes.Count)
				return VisibleItems.Count;

			if (rootIndex == 0)
				return 0;

			if (TryGetVisibleIndex(rootNodes[rootIndex].Item, out var visibleIndex))
				return visibleIndex;

			return VisibleItems.Count;
		}

		private int ClampRootIndex(int rootIndex)
		{
			if (rootIndex < 0 || rootIndex > rootNodes.Count)
				return rootNodes.Count;

			return rootIndex;
		}

		private void RegisterSubtree(DetailsTreeNode node)
		{
			nodesByItem[node.Item] = node;
			foreach (var child in node.Children)
				RegisterSubtree(child);
		}

		private void UnregisterSubtree(DetailsTreeNode node)
		{
			CancelLoad(node.Item);
			nodesByItem.Remove(node.Item);

			foreach (var child in node.Children)
				UnregisterSubtree(child);
		}

		private static bool AreImmediateChildrenSelected(DetailsTreeNode node, HashSet<ListedItem> selectedItems)
		{
			if (node.Children.Count == 0)
				return false;

			foreach (var child in node.Children)
			{
				if (!selectedItems.Contains(child.Item))
					return false;
			}

			return true;
		}

		private IReadOnlyList<ListedItem> RemoveVisibleRange(int startIndex, int removeCount)
		{
			if (removeCount <= 0)
				return [];

			var removedItems = new List<ListedItem>(removeCount);
			for (int i = 0; i < removeCount; i++)
				removedItems.Add(VisibleItems[startIndex + i]);

			VisibleItems.BeginBulkOperation();
			try
			{
				VisibleItems.RemoveRange(startIndex, removeCount);
				RemoveVisibleIndexes(removedItems);
				RemoveVisiblePaths(removedItems);
				ReindexVisibleItemsFrom(startIndex);
			}
			finally
			{
				VisibleItems.EndBulkOperation();
			}

			return removedItems;
		}

		private void RemoveVisibleItemsIfContiguous(int startIndex, IReadOnlyList<ListedItem> expectedItems, int expectedCount)
		{
			if (expectedCount <= 0 || startIndex + expectedCount > VisibleItems.Count)
				return;

			for (int i = 0; i < expectedCount; i++)
			{
				if (!ReferenceEquals(VisibleItems[startIndex + i], expectedItems[i]))
					return;
			}

			RemoveVisibleRange(startIndex, expectedCount);
		}

		private List<ListedItem> GetVisibleDescendantItems()
		{
			var descendants = new List<ListedItem>();
			for (int i = 0; i < VisibleItems.Count; i++)
			{
				if (nodesByItem.TryGetValue(VisibleItems[i], out var node) && node.Parent is not null)
					descendants.Add(node.Item);
			}

			return descendants;
		}

		private void ResetRootNodes()
		{
			foreach (var node in rootNodes)
				node.ResetExpansionRecursive();
		}

		private bool TryGetVisibleIndex(ListedItem item, out int index)
		{
			if (visibleIndexes.TryGetValue(item, out index) &&
				index >= 0 &&
				index < VisibleItems.Count &&
				ReferenceEquals(VisibleItems[index], item))
			{
				return true;
			}

			index = -1;
			return false;
		}

		private void ReindexVisibleItemsFrom(int startIndex)
		{
			for (int i = startIndex; i < VisibleItems.Count; i++)
				visibleIndexes[VisibleItems[i]] = i;
		}

		private void RemoveVisibleIndexes(IEnumerable<ListedItem> items)
		{
			foreach (var item in items)
				visibleIndexes.Remove(item);
		}

		private void RegisterVisiblePath(ListedItem item)
		{
			if (!string.IsNullOrWhiteSpace(item.ItemPath))
				visibleItemsByPath[item.ItemPath] = item;
		}

		private void RemoveVisiblePaths(IEnumerable<ListedItem> items)
		{
			foreach (var item in items)
			{
				if (!string.IsNullOrWhiteSpace(item.ItemPath) &&
					visibleItemsByPath.TryGetValue(item.ItemPath, out var mappedItem) &&
					ReferenceEquals(mappedItem, item))
				{
					visibleItemsByPath.Remove(item.ItemPath);
				}
			}
		}

		private void CancelAllLoads()
		{
			foreach (var cancellation in loadCancellations.Values)
				cancellation.Cancel();

			loadCancellations.Clear();
		}

		private void CancelLoad(ListedItem item)
		{
			if (!loadCancellations.Remove(item, out var cancellation))
				return;

			cancellation.Cancel();
		}
	}
}
