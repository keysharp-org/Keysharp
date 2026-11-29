using Keysharp.Builtins;
namespace Keysharp.Internals.Os
{
	internal abstract class ControlManagerBase
	{
		internal static bool TryParseMenuPosition(string selector, out int index)
		{
			if (!string.IsNullOrEmpty(selector) && selector.EndsWith('&')
				&& int.TryParse(selector.AsSpan().Trim('&'), out var position) && position > 0)
			{
				index = position - 1;
				return true;
			}

			index = -1;
			return false;
		}

		/// <summary>
		/// The item a MenuSelect path names, or null in <paramref name="menuItem"/> when there is none. False when
		/// an error was raised and the script continued it, and the caller then returns at once without raising
		/// another.
		/// </summary>
		internal static bool TryGetMenuItem(MenuStrip strip, out ToolStripMenuItem menuItem, params object[] items)
		{
			menuItem = null;
			for (var i = 0; i < items.Length; i++)
			{
				if (!items[i].CoerceString(out var item))
				{
					menuItem = null;
					return false;
				}

				if (i > 0 && item.Length == 0)
					continue;

				var candidates = i == 0 ? strip.Items : menuItem.DropDownItems;
				menuItem = null;
				if (TryParseMenuPosition(item, out var n))
				{
					if (n >= candidates.Count)
					{
						_ = Errors.ValueErrorOccurred($"Index {n + 1} was outside the menu length of {candidates.Count}.", item);
						return false;
					}
					menuItem = candidates[n] as ToolStripMenuItem;
				}
				else
					foreach (ToolStripItem candidate in candidates)
					{
						if (MenuMatchHelper(candidate.Text, item))
						{
							menuItem = candidate as ToolStripMenuItem;
							break;
						}
					}
				if (menuItem == null)
					break;
			}

			return true;
		}

		internal static bool MenuMatchHelper(string menuText, string match)
		{
			var matchFound = menuText.StartsWith(match, StringComparison.CurrentCultureIgnoreCase);

			if (!matchFound && menuText.Contains('&'))
			{
				var tempsb = new StringBuilder(menuText.Length);

				for (var ii = 0; ii < menuText.Length; ii++)//This logic gotten from AHK to remove every other ampersand.
				{
					if (menuText[ii] == '&')
						ii++;

					if (ii < menuText.Length)
						_ = tempsb.Append(menuText[ii]);
					else
						break;
				}

				menuText = tempsb.ToString();
				matchFound = menuText.StartsWith(match, StringComparison.CurrentCultureIgnoreCase);
			}

			return matchFound;
		}

		internal abstract long ControlAddItem(string str, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void ControlChooseIndex(int n, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract long ControlChooseString(string str, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void ControlClick(object ctrlorpos, object title, object text, string whichButton, int clickCount, string options, object excludeTitle, object excludeText);

		internal abstract void ControlDeleteItem(int n, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract long ControlFindItem(string str, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void ControlFocus(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract long ControlGetChecked(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract string ControlGetChoice(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal virtual string ControlGetClassNN(object ctrl, object title, object text, object excludeTitle, object excludeText)
		{
			if (WindowSearch.TrySearchControl(ctrl, title, text, excludeTitle, excludeText, out var item, out var target, true) && item != null)
			{
				var parent = WindowSearch.GetControlReferenceWindow(item, target);
				return Platform.Window.TryEnumerateChildren(parent.Handle, out var controls)
					? WindowQuery.ClassNNs(controls).FirstOrDefault(c => c.Control == item.Handle).ClassNN ?? item.ClassName
					: item.ClassName;
			}

			return DefaultObject;
		}

		internal virtual long ControlGetEnabled(object ctrl, object title, object text, object excludeTitle, object excludeText)
		{
			if (WindowSearch.SearchControl(ctrl, title, text, excludeTitle, excludeText) is WindowInfoBase item)
				return item.Enabled ? 1L : 0L;

			return 0L;
		}

		internal abstract long ControlGetExStyle(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract long ControlGetFocus(object title, object text, object excludeTitle, object excludeText);

		internal virtual long ControlGetHwnd(object ctrl, object title, object text, object excludeTitle, object excludeText)
		{
			if (WindowSearch.SearchControl(ctrl, title, text, excludeTitle, excludeText) is WindowInfoBase item)
				return item.Handle.ToInt64();
			else
				return 0L;
		}

		internal abstract long ControlGetIndex(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract object ControlGetItems(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void ControlGetPos(ref object outX, ref object outY, ref object outWidth, ref object outHeight, object ctrl = null, object title = null, object text = null, object excludeTitle = null, object excludeText = null);

		internal abstract long ControlGetStyle(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract string ControlGetText(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal virtual long ControlGetVisible(object ctrl, object title, object text, object excludeTitle, object excludeText)
		{
			if (WindowSearch.SearchControl(ctrl, title, text, excludeTitle, excludeText) is WindowInfoBase item)
			{
				if (Control.FromHandle(item.Handle) is Control ctrl2)
					return ctrl2.Visible ? 1L : 0L;
				else
					return item.Visible ? 1L : 0L;
			}

			return 0L;
		}

		internal virtual void ControlHide(object ctrl, object title, object text, object excludeTitle, object excludeText) =>
		ShowHideHelper(false, ctrl, title, text, excludeTitle, excludeText);

		internal abstract void ControlHideDropDown(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void ControlMove(int x, int y, int width, int height, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void ControlSend(string str, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void ControlSendText(string str, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void ControlSetChecked(object val, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void ControlSetEnabled(object val, object ctrl, object title, object text, object excludeTitle, object excludeText);

		//internal abstract void ControlSetText(string str, object ctrl, object title, object text, object excludeTitle, object excludeText);
		internal virtual void ControlSetText(string str, object ctrl, object title, object text, object excludeTitle, object excludeText)
		{
			if (WindowSearch.SearchControl(ctrl, title, text, excludeTitle, excludeText) is WindowInfoBase item)
			{
				if (Control.FromHandle(item.Handle) is Control ctrl2)//No matter what I've tried, sending WM_SETTEXT will not work with buttons, however this method works flawlessly.
					ctrl2.Text = str;
				else
					_ = Platform.Window.TrySetTitle(item.Handle, str);//Just in case... it seems to work on text boxes.

				WindowInfoBase.DoControlDelay();
			}
		}

		internal virtual void ControlShow(object ctrl, object title, object text, object excludeTitle, object excludeText) =>
		ShowHideHelper(true, ctrl, title, text, excludeTitle, excludeText);

		internal abstract void ControlShowDropDown(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract long EditGetCurrentCol(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract long EditGetCurrentLine(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract string EditGetLine(int n, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract long EditGetLineCount(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract string EditGetSelectedText(object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void EditPaste(string str, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract object ListViewGetContent(string options, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract void MenuSelect(object title, object text, object menu, object sub1, object sub2, object sub3, object sub4, object sub5, object sub6, object excludeTitle, object excludeText);

		internal abstract void PostMessage(uint msg, nint wparam, nint lparam, object ctrl, object title, object text, object excludeTitle, object excludeText);

		internal abstract long SendMessage(uint msg, object wparam, object lparam, object ctrl, object title, object text, object excludeTitle, object excludeText, int timeout);

		/// <summary>Accepts an integer or an object's integer Ptr without truncating floats.</summary>
		internal static bool CoerceMessageParam(object value, out nint param)
		{
			if (value is string { Length: 0 })
				value = 0L;

			if (value is IPointable pointable)
				value = pointable.Ptr;
			else if (value is Any)
			{
				var pointer = Script.GetPropertyValueOrNull(value, "Ptr");

				if (pointer == null)
				{
					param = 0;
					_ = Errors.MissingPropertyErrorOccurred(value, "Ptr");
					return false;
				}

				if (pointer is not (long or bool))
				{
					param = 0;
					_ = Errors.ExpectedTypeErrorOccurred("Integer", pointer);
					return false;
				}

				value = pointer;
			}

			var ok = value.CoerceLong(out var number, 0L, false);
			param = (nint)number;
			return ok;
		}

		internal static int FindExactListItemIndex(IReadOnlyList<string> items, string target)
		{
			if (items == null || target == null)
				return -1;

			for (var i = 0; i < items.Count; i++)
			{
				if (string.Equals(items[i], target, StringComparison.OrdinalIgnoreCase))
					return i;
			}

			return -1;
		}

		internal static int FindPrefixListItemIndex(IReadOnlyList<string> items, string prefix)
		{
			if (items == null || prefix == null)
				return -1;

			for (var i = 0; i < items.Count; i++)
			{
				if (items[i] != null && items[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
					return i;
			}

			return -1;
		}

		internal static long CountTextLines(string text) =>
			(text ?? string.Empty).AsSpan().Count('\n') + 1L;

		internal static bool TryGetTextLine(string text, int oneBasedLine, out string lineText, out int totalLines)
		{
			lineText = string.Empty;
			totalLines = 0;

			if (oneBasedLine < 1)
				return false;

			var rest = (text ?? string.Empty).AsSpan();

			for (var i = 1; i < oneBasedLine; i++)
			{
				var lineBreak = rest.IndexOf('\n');

				if (lineBreak < 0)
				{
					totalLines = i;
					return false;
				}

				rest = rest[(lineBreak + 1)..];
			}

			var end = rest.IndexOf('\n');
			lineText = (end < 0 ? rest : rest[..end]).TrimEnd('\r').ToString();
			return true;
		}

		internal static long ComputeLineFromOffset(string text, int offset)
		{
			var value = text ?? string.Empty;
			var clamped = Math.Clamp(offset, 0, value.Length);
			return value.AsSpan(0, clamped).Count('\n') + 1L;
		}

		internal static long ComputeColFromOffset(string text, int offset)
		{
			var value = text ?? string.Empty;
			var clamped = Math.Clamp(offset, 0, value.Length);
			var before = value.AsSpan(0, clamped);
			return before.Length - before.LastIndexOf('\n');
		}

		internal static string ApplyTextPaste(string existingText, int selStart, int selLength, string replacement)
		{
			var value = existingText ?? string.Empty;
			var insert = replacement ?? string.Empty;
			var start = Math.Clamp(selStart, 0, value.Length);
			var length = Math.Clamp(selLength, 0, value.Length - start);
			return string.Concat(value.AsSpan(0, start), insert.AsSpan(), value.AsSpan(start + length));
		}

		internal readonly record struct ListViewQueryOptions(bool Focused, bool Count, bool Selected, bool CountCols, int ColumnIndex);

		internal static ListViewQueryOptions ParseListViewQueryOptions(string options)
		{
			var focused = false;
			var count = false;
			var selected = false;
			var countCols = false;
			var col = int.MinValue;

			foreach (var opt in Options.ParseOptions(options))
			{
				if (string.Compare(opt, "focused", true) == 0)
					focused = true;
				else if (string.Compare(opt, "count", true) == 0)
					count = true;
				else if (string.Compare(opt, "selected", true) == 0)
					selected = true;
				else if (string.Compare(opt, "col", true) == 0)
					countCols = true;
				else if (Options.TryParse(opt, "col", ref col))
					col--;
			}

			return new ListViewQueryOptions(focused, count, selected, countCols, col);
		}

		internal static bool TryEvaluateListViewRows(
			IReadOnlyList<IReadOnlyList<string>> rows,
			int columnCount,
			int focusedRowIndex,
			IReadOnlyCollection<int> selectedIndices,
			in ListViewQueryOptions opts,
			out object result,
			out int outOfRangeColumnCount)
		{
			result = string.Empty;
			outOfRangeColumnCount = 0;

			if (opts.Count && opts.Focused)
			{
				result = focusedRowIndex >= 0 ? focusedRowIndex + 1L : 0L;
				return true;
			}

			if (opts.Count && opts.Selected)
			{
				result = (long)(selectedIndices?.Count ?? 0);
				return true;
			}

			if (opts.Count && opts.CountCols)
			{
				result = (long)Math.Max(0, columnCount);
				return true;
			}

			if (opts.Count)
			{
				result = (long)(rows?.Count ?? 0);
				return true;
			}

			var effectiveCols = Math.Max(0, columnCount);

			if (opts.ColumnIndex != int.MinValue && (opts.ColumnIndex < 0 || opts.ColumnIndex >= effectiveCols))
			{
				outOfRangeColumnCount = effectiveCols;
				return false;
			}

			if (rows == null || rows.Count == 0)
				return true;

			IEnumerable<int> targetRows = opts.Focused
				? (focusedRowIndex >= 0 && focusedRowIndex < rows.Count ? [focusedRowIndex] : [])
				: opts.Selected
					? (selectedIndices ?? [])
					: Enumerable.Range(0, rows.Count);

			var sb = new StringBuilder(256);
			var firstRow = true;

			foreach (var rowIndex in targetRows)
			{
				if (rowIndex < 0 || rowIndex >= rows.Count)
					continue;

				if (!firstRow)
					_ = sb.Append('\n');

				firstRow = false;
				var cells = rows[rowIndex];

				if (opts.ColumnIndex >= 0)
				{
					_ = sb.Append(opts.ColumnIndex < cells.Count ? cells[opts.ColumnIndex] ?? string.Empty : string.Empty);
				}
				else
				{
					for (var c = 0; c < effectiveCols; c++)
					{
						if (c > 0)
							_ = sb.Append('\t');

						_ = sb.Append(c < cells.Count ? cells[c] ?? string.Empty : string.Empty);
					}
				}
			}

			result = sb.ToString();
			return true;
		}

		internal static Rectangle MergeControlMoveBounds(Rectangle currentScreenRect, Point windowOrigin, int x, int y, int width, int height, out bool setPosition, out bool setSize)
		{
			setPosition = x != int.MinValue || y != int.MinValue;
			setSize = width != int.MinValue || height != int.MinValue;
			return new Rectangle(
				x == int.MinValue ? currentScreenRect.X : windowOrigin.X + x,
				y == int.MinValue ? currentScreenRect.Y : windowOrigin.Y + y,
				width == int.MinValue ? currentScreenRect.Width : width,
				height == int.MinValue ? currentScreenRect.Height : height);
		}

		internal static bool IsMacAccessibilityControlVisible(bool hasHiddenAttr, bool hidden, Rectangle bounds) =>
			!(hasHiddenAttr && hidden) && bounds.Width > 0 && bounds.Height > 0;

		internal static bool ResolveToggleValue(ToggleValueType toggle, bool current) =>
			toggle == ToggleValueType.Toggle ? !current : toggle == ToggleValueType.On;

		private static void ShowHideHelper(bool val, object ctrl, object title, object text, object excludeTitle, object excludeText)
		{
			if (WindowSearch.SearchControl(ctrl, title, text, excludeTitle, excludeText) is WindowInfoBase item)
			{
				if (Control.FromHandle(item.Handle) is Control ctrl2)
					ctrl2.Visible = val;
				else
					_ = val ? Platform.Window.TryShow(item.Handle) : Platform.Window.TryHide(item.Handle);

				WindowInfoBase.DoControlDelay();
			}
		}
	}
}
