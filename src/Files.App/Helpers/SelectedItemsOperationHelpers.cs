// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.Helpers
{
	public static class SelectedItemsOperationHelpers
	{
		public static List<ListedItem> GetTopLevelItems(IEnumerable<ListedItem> items)
		{
			var itemList = items
				.Where(item => item is not null && !string.IsNullOrWhiteSpace(item.ItemPath))
				.Distinct()
				.ToList();

			if (itemList.Count <= 1)
				return itemList;

			return itemList
				.Where(item => !itemList.Any(parent => IsNestedUnderSelectedFolder(item, parent)))
				.ToList();
		}

		private static bool IsNestedUnderSelectedFolder(ListedItem item, ListedItem parent)
		{
			if (ReferenceEquals(item, parent) ||
				parent.PrimaryItemAttribute is not Windows.Storage.StorageItemTypes.Folder ||
				string.Equals(item.ItemPath, parent.ItemPath, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			try
			{
				return item.ItemPath.IsSubPathOf(parent.ItemPath);
			}
			catch (Exception ex) when (ex is ArgumentException or NotSupportedException or UriFormatException or SystemIO.IOException)
			{
				var itemPath = item.ItemPath.TrimPath() ?? item.ItemPath;
				var parentPath = parent.ItemPath.TrimPath() ?? parent.ItemPath;

				return itemPath.Length > parentPath.Length &&
					(itemPath.StartsWith(parentPath + "\\", StringComparison.OrdinalIgnoreCase) ||
					itemPath.StartsWith(parentPath + "/", StringComparison.OrdinalIgnoreCase));
			}
		}
	}
}
