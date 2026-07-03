// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.ViewModels.Layouts
{
	public sealed class DetailsTreeNode
	{
		private bool isExpanded;
		private bool isLoading;
		private bool childrenLoaded;

		public DetailsTreeNode(ListedItem item, DetailsTreeNode? parent)
		{
			Item = item;
			Parent = parent;
			Depth = parent is null ? 0 : parent.Depth + 1;
			item.SetTreeNodeState(Depth, false, false, item.IsTreeKnownEmpty, false);
		}

		public ListedItem Item { get; }

		public DetailsTreeNode? Parent { get; }

		public int Depth { get; }

		public List<DetailsTreeNode> Children { get; } = [];

		public bool ChildrenLoaded
		{
			get => childrenLoaded;
			internal set => childrenLoaded = value;
		}

		public bool IsExpanded
		{
			get => isExpanded;
			internal set
			{
				if (isExpanded == value)
					return;

				isExpanded = value;
				Item.IsTreeExpanded = value;
			}
		}

		public bool IsLoading
		{
			get => isLoading;
			internal set
			{
				if (isLoading == value)
					return;

				isLoading = value;
				Item.IsTreeLoading = value;
			}
		}

		internal void ReplaceChildren(IReadOnlyList<ListedItem> items)
		{
			Children.Clear();
			if (Children.Capacity < items.Count)
				Children.Capacity = items.Count;

			for (int i = 0; i < items.Count; i++)
				Children.Add(new DetailsTreeNode(items[i], this));

			ChildrenLoaded = true;
		}

		internal void AppendVisibleDescendantItems(List<ListedItem> items)
		{
			foreach (var child in Children)
			{
				items.Add(child.Item);

				if (!child.IsExpanded)
					continue;

				child.AppendVisibleDescendantItems(items);
			}
		}

		internal void AppendVisibleDescendantItems(List<ListedItem> items, HashSet<ListedItem> queuedItems)
		{
			foreach (var child in Children)
			{
				if (queuedItems.Add(child.Item))
					items.Add(child.Item);

				if (!child.IsExpanded)
					continue;

				child.AppendVisibleDescendantItems(items, queuedItems);
			}
		}

		internal void ResetExpansionRecursive()
		{
			IsExpanded = false;
			IsLoading = false;

			foreach (var child in Children)
				child.ResetExpansionRecursive();
		}
	}
}
