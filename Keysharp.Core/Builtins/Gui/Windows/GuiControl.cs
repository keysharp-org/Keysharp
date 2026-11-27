#if WINDOWS
namespace Keysharp.Builtins
{
	public partial class Gui : KeysharpObject, I__Enum, IEnumerable<(object, object)>
	{
		public partial class Control : KeysharpObject
		{
			[RequiresUIThread]
			public string ClassNN { get { ThrowIfDestroyed(); return WindowQuery.CreateWindow(_control.Handle) is WindowInfoBase wi ? wi.ClassNN : ""; } }


			public object Gui => gui.TryGetTarget(out var g) ? g : Errors.ErrorOccurred("GUI control's parent GUI is no longer available.");

			public long Hwnd
			{
				get
				{
					var handle = Volatile.Read(ref cachedHwnd);
					return handle != 0 ? handle : (long)Errors.ErrorOccurred("The control is destroyed.", 0L);
				}
			}

			[RequiresUIThread]
			public string NetClassNN { get { ThrowIfDestroyed(); return WindowQuery.CreateWindow(_control.Handle) is WindowInfoBase wi ? wi.NetClassNN : ""; } }

			[RequiresUIThread]
			public object Parent
			{
				// A control's parent is either the container control holding it (a GroupBox or Tab page) or the
				// GUI's own form. Return the script object in both cases: handing back the toolkit control would
				// give a script an object with no script semantics, and it could not be assigned back here.
				get { ThrowIfDestroyed(); return ParentObject(_control?.Parent); }

				set
				{
					ThrowIfDestroyed();

					if (value is Gui.Control gc)
						_control.Parent = gc._control;
					else if (value is Forms.Control c)
						_control.Parent = c;
				}
			}

			[RequiresUIThread]
			public object Text
			{
				get
				{
					ThrowIfDestroyed();

					if (_control is KeysharpListBox lb)
					{
						if (lb.SelectionMode == SelectionMode.One)
						{
							if (lb.SelectedIndex > 0 && lb.SelectedItem is string s)
								return s;
						}
						else
							return new Array(lb.SelectedItems);
					}

					if (_control is KeysharpComboBox cb)
					{
						if (cb.DropDownStyle == ComboBoxStyle.DropDownList && cb.SelectedIndex > 0 && cb.SelectedItem is string s)
							return s;
						else
							return cb.Text;
					}

					if (_control is KeysharpStatusStrip ss)
						return ss.Items.Count > 0 ? ss.Items[0].Text : "";

					if (_control is KeysharpTabControl tc && tc.SelectedTab is TabPage tp)
						return tp.Text;
					else if (_control is KeysharpGroupBox gb)
						return gb.Text;
					else
						return _control.Text;
				}
				set
				{
					ThrowIfDestroyed();

					if (!value.CoerceString(out var s))
						return;

					if (this is List list && _control is KeysharpListBox or KeysharpComboBox)
						_ = list.ChooseItem(s, true);
					else if (_control is KeysharpTabControl tc)
						tc.SelectTab(s);
					else if (_control is KeysharpGroupBox gb)
						gb.Text = s;
					//A status bar's text is its first part's, as SetWindowText sets it in AutoHotkey.
					else if (this is StatusBar sb)
						_ = sb.SetText(s);
					else
						_control.Text = s;

					if (ParentForm is { Visible: true })
						_control.Refresh();
				}
			}

			[RequiresUIThread]
			public object Value
			{
				get
				{
					ThrowIfDestroyed();

					if (_control is KeysharpUpDown upDown)
						return (long)upDown.Value;
					else if (_control is KeysharpNumericUpDown nud)
					{
						decimal v = decimal.Round(nud.Value, nud.DecimalPlaces);
						if (v == decimal.Truncate(v) && v >= long.MinValue && v <= long.MaxValue)
							return (long)v;
						return (double)v;
					}
					else if (_control is KeysharpCheckBox cb)
					{
						if (cb.CheckState == CheckState.Checked)
							return 1L;
						else if (cb.CheckState == CheckState.Unchecked)
							return 0L;
						else
							return -1L;
					}
					else if (_control is KeysharpRadioButton rb)
						return rb.Checked ? 1L : 0L;
					else if (_control is KeysharpComboBox cmb)
					{
						if (cmb.DropDownStyle == ComboBoxStyle.DropDown)
						{
							var indexof = cmb.Items.IndexOf(cmb.Text);

							if (indexof == -1)
								return 0L;
						}

						return (long)cmb.SelectedIndex + 1;
					}
					else if (_control is KeysharpListBox lb)
					{
						return lb.SelectionMode == SelectionMode.One
							   ? (long)lb.SelectedIndex + 1
							   : new Array(lb.SelectedIndices.Cast<int>().Select(x => (long)x + 1));
					}
					else if (_control is KeysharpDateTimePicker dtp)
						return dtp.ShowCheckBox && !dtp.Checked ? "" : Conversions.ToYYYYMMDDHH24MISS(dtp.Value);
					else if (_control is KeysharpMonthCalendar mc)
					{
						if (mc.MaxSelectionCount == 1)
						{
							return $"{mc.SelectionStart:yyyyMMdd}";
						}
						else
						{
							if (mc.SelectionStart.Date == mc.SelectionEnd.Date)
								return $"{mc.SelectionStart:yyyyMMdd}";
							else
								return $"{mc.SelectionStart:yyyyMMdd}-{mc.SelectionEnd:yyyyMMdd}";
						}
					}
					else if (_control is KeysharpTrackBar tb)
						return (long)tb.Value;
					else if (_control is KeysharpProgressBar pb)
						return (long)pb.Value;
					else if (_control is KeysharpTabControl tc)
						return (long)tc.SelectedIndex + 1;
					//A StatusBar has no value in AutoHotkey, only the text of its parts.
					else if (_control is KeysharpStatusStrip)
						return DefaultObject;
					else if (_control is KeysharpPictureBox pic)
						return pic.Filename;
					else if (_control is KeysharpActiveX kax)
						return kax.Iid;
					else if (_control is Forms.Control ctrl)
						return Conversions.ReplaceLineEndings(ctrl.Text);
					return DefaultObject;
				}
				set
				{
					ThrowIfDestroyed();

					if (!value.CoerceString(out var val))
						return;

					if (_control is KeysharpUpDown upDown)
					{
						if (!value.CoerceInt(out var position))
							return;

						upDown.Value = position;
					}
					else if (_control is KeysharpNumericUpDown nud)
					{
						if (!TryGetUpDownValue(value, out var number))
							return;

						nud.Value = number <= (double)nud.Minimum ? nud.Minimum
							: number >= (double)nud.Maximum ? nud.Maximum : (decimal)number;
					}
					else if (_control is KeysharpCheckBox cb)
					{
						if (!TryGetCheckValue(value, true, out var state))
							return;

						cb.CheckState = state == -1 ? CheckState.Indeterminate : state == 1 ? CheckState.Checked : CheckState.Unchecked;
					}
					else if (_control is KeysharpRadioButton rb)
					{
						if (!TryGetCheckValue(value, false, out var state))
							return;

						rb.Checked = state == 1;
					}
					else if (this is List list && _control is KeysharpListBox or KeysharpComboBox)
					{
						if (!value.CoerceLong(out var position))
							return;

						_ = list.ChooseItem(position, true);
					}
					else if (_control is KeysharpDateTimePicker dtp)
					{
						if (val.Length == 0)
						{
							if (dtp.ShowCheckBox)
								dtp.Checked = false;
						}
						else if (TryGetDateValue(val, value, out var date) && date >= dtp.MinDate && date <= dtp.MaxDate)
						{
							dtp.Value = date;
							if (dtp.ShowCheckBox)
								dtp.Checked = true;
						}
					}
					else if (_control is KeysharpMonthCalendar mc)
					{
						if (!TryGetCalendarValue(val, value, out var start, out var end))
							return;

						if (mc.MaxSelectionCount == 1)
							end = start;

						if (start > end)
							(start, end) = (end, start);

						if (start.Date >= mc.MinDate.Date && end.Date <= mc.MaxDate.Date)
							mc.SelectionRange = new SelectionRange(start.Date, end.Date);
					}
					else if (_control is KeysharpTrackBar tb)
					{
						if (!value.CoerceInt(out var position))
							return;

						tb.Value = Math.Clamp(position, tb.Minimum, tb.Maximum);
					}
					else if (_control is KeysharpProgressBar pb)
					{
						if (!value.CoerceInt(out var ival))
							return;

						pb.Value = Math.Clamp(ival, pb.Minimum, pb.Maximum);
					}
					else if (_control is KeysharpTabControl tc)
						SetTabValue(tc, value);
					else if (_control is KeysharpStatusStrip)
						_ = Errors.ErrorOccurred("Invalid usage.");
					else if (_control is KeysharpPictureBox pic)
						SetPicture(pic, val);
					else if (_control is Forms.Control ctrl)
						ctrl.Text = Conversions.ReplaceLineEndings(val, Environment.NewLine);

					if (ParentForm is { Visible: true })
						_control.Refresh();
				}
			}

			public Control(params object[] args)
			{
				//Refused rather than half-built, and checked by type rather than just by count: a Control with
				//no toolkit control behind it has no working member at all, and reaching through the null raises
				//a NullReferenceException that escapes the script's try/catch and kills the thread.
				if (args == null || args.Length < 3 || args[0] is not Keysharp.Builtins.Gui || args[1] is not System.Windows.Forms.Control || args[2] == null)
					throw new Error("Gui.Control cannot be constructed directly; add controls with Gui.Add().");

				var g = args[0] as Gui;
				var control = args[1] as System.Windows.Forms.Control;
				var name = args[2].ToString();
				var wrap = args.Length > 3 ? args[3].Ab() : false;
				gui = new WeakReference<Gui>(g);
				typename = name;
				_control = control;
				_control.Tag = new GuiTag()
				{
					GuiControl = this,
					Index = _control.Parent != null ? _control.Parent.Controls.Count : 0
				};
				_control.HandleCreated += (_, _) => Volatile.Write(ref cachedHwnd, _control.Handle.ToInt64());
				_control.HandleDestroyed += (_, _) =>
				{
					//A recreated handle keeps the control, so a reader on another thread must not see it as destroyed meanwhile.
					if (!_control.RecreatingHandle)
						Volatile.Write(ref cachedHwnd, 0L);
				};

				if (_control.IsHandleCreated)
					cachedHwnd = _control.Handle.ToInt64();

				if (wrap)//Just a holder for the controls in the main window.
					return;

				_control.Click += _control_Click;
				_control.DoubleClick += _control_DoubleClick;

				if (_control is KeysharpStatusStrip ss)
				{
					ss.ItemClicked += Ss_ItemClicked;
				}
				else if (_control is KeysharpLinkLabel ll)
				{
					ll.LinkClicked += _control_Click;
				}
				else if (_control is KeysharpListView lv)
				{
					lv.ColumnClick += Lv_ColumnClick;
					lv.ItemChecked += Lv_ItemChecked;
					lv.AfterLabelEdit += Lv_AfterLabelEdit;
					lv.SelectedIndexChanged += Lv_SelectedIndexChanged;
					lv.ItemSelectionChanged += Lv_ItemSelectionChanged;
				}
				else if (_control is KeysharpTreeView tv)
				{
					tv.AfterCheck += Tv_AfterCheck;
					tv.AfterLabelEdit += Tv_AfterLabelEdit;
					tv.AfterExpand += Tv_AfterExpand;
					tv.AfterSelect += Tv_AfterSelect;
					tv.NodeMouseClick += Tv_NodeMouseClick;
				}
				else if (_control is KeysharpTrackBar tb)
				{
					tb.MouseCaptureChanged += Tb_MouseCaptureChanged;
					tb.ValueChanged += Tb_ValueChanged;
				}
				else if (_control is KeysharpTabControl tc)
				{
					tc.Selected += Tc_Selected;
				}
				else if (_control is KeysharpNumericUpDown nud)
				{
					nud.ValueChanged += Nud_ValueChanged;
				}
				else if (_control is KeysharpUpDown upDown)
				{
					upDown.ValueChanged += Nud_ValueChanged;
				}
				else if (_control is HotkeyBox hkb)
				{
					hkb.TextChanged += Hkb_TextChanged;
				}
				else if (_control is KeysharpMonthCalendar mc)
				{
					mc.DateChanged += Mc_DateChanged;
				}
				else if (_control is KeysharpDateTimePicker dtp)
				{
					dtp.ValueChanged += Dtp_ValueChanged;
				}
				else if (_control is KeysharpTextBox txt)
				{
					txt.TextChanged += Txt_TextChanged;
				}
				else if (_control is KeysharpRichEdit rtb)
				{
					rtb.TextChanged += Txt_TextChanged;
				}
				else if (_control is KeysharpListBox lb)
				{
					lb.SelectedIndexChanged += Lb_SelectedIndexChanged;
				}
				else if (_control is KeysharpComboBox cmb)
				{
					cmb.SelectedIndexChanged += Cmb_SelectedIndexChanged;
				}

				_control.GotFocus += _control_GotFocus;
				_control.LostFocus += _control_LostFocus;
			}

			[RequiresUIThread]
			public object Move(object x = null, object y = null, object width = null, object height = null)
			{
				ThrowIfDestroyed();

				var _x = long.MinValue;
				var _y = long.MinValue;
				var w = long.MinValue;
				var h = long.MinValue;

				if ((x is not null && !x.CoerceLong(out _x))
						|| (y is not null && !y.CoerceLong(out _y))
						|| (width is not null && !width.CoerceLong(out w))
						|| (height is not null && !height.CoerceLong(out h)))
					return DefaultObject;

				var scale = ((Gui)Gui).DpiScale;
				Point offset = Parent == null || Parent.GetControl() is Form ? Point.Empty : Parent.GetControl().GetLocationRelativeToForm();

				if (_x != long.MinValue)
					_control.Left = Convert.ToInt32(_x * scale - offset.X);

				if (_y != long.MinValue)
					_control.Top = Convert.ToInt32(_y * scale - offset.Y);

				//A Text otherwise keeps fitting its caption, which overrides the size given here.
				if ((w != long.MinValue || h != long.MinValue) && _control is KeysharpLabel label)
					label.FixSize();

				if (w != long.MinValue)
					_control.Width = Convert.ToInt32(w * scale);

				if (h != long.MinValue)
					_control.Height = Convert.ToInt32(h * scale);

				return DefaultObject;
			}

			[RequiresUIThread]
			public object OnCommand(object notifyCode, object callback, object addRemove = null)
			{
				ThrowIfDestroyed();

				if (!notifyCode.CoerceLong(out var code))
					return DefaultObject;

				return HandleOnCommandNotify(code, callback, addRemove, 1, ref commandHandlers);
			}


			[RequiresUIThread]
			public object OnNotify(object notifyCode, object callback, object addRemove = null)
			{
				ThrowIfDestroyed();

				if (!notifyCode.CoerceLong(out var code))
					return DefaultObject;

				return HandleOnCommandNotify(code, callback, addRemove, 2, ref notifyHandlers);
			}

			[RequiresUIThread]
			public object Opt(object options)
			{
				ThrowIfDestroyed();

				if (gui == null || !gui.TryGetTarget(out var g))
					return Errors.ErrorOccurred("GUI control's parent GUI is no longer available.");

				if (!options.CoerceString(out var optionText))
					return DefaultObject;

				var opts = g.ParseOpt(typename.ToLowerInvariant(), _control.Text, optionText);

				if (opts.dpiresize.HasValue)
					dpiResize = opts.dpiresize.Value;

				if (opts.redraw.HasValue)
				{
					if (opts.redraw == false)
					{
						_control.SuspendDrawing();
					}
					else
					{
						if (_control is KeysharpListView klv)
							klv.SetListViewColumnSizes();

						_control.ResumeDrawing();
					}
				}

				if (opts.c.HasValue && opts.c.Value != _control.ForeColor)
				{
					if (_control is KeysharpDateTimePicker dtp)
						dtp.CalendarForeColor = opts.c.Value;
					else if (_control is KeysharpMonthCalendar mc)
						mc.TitleForeColor = opts.c.Value;

					_control.ForeColor = opts.c.Value;
				}

				if (_control is KeysharpButton)
				{
					if (opts.btndef.HasValue)
						g.form.AcceptButton = opts.btndef == true ? (IButtonControl)_control : null;
				}
				else if (_control is KeysharpListBox lb)
				{
					if (opts.vscroll.HasValue)
						lb.ScrollAlwaysVisible = opts.vscroll.Value;

					if (opts.hscrollamt != int.MinValue)
						lb.HorizontalScrollbar = true;

					if (opts.hscrollamt > 0)
						lb.HorizontalExtent = opts.hscrollamt;

					if (opts.sort.HasValue)
						lb.Sorted = opts.sort.Value;
				}
				else if (_control is KeysharpComboBox cb)
				{
					if (opts.sort.IsTrue())
					{
						cb.Sorted = true;

						if (cb.DropDownStyle != ComboBoxStyle.DropDownList)
						{
							cb.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
							cb.AutoCompleteSource = AutoCompleteSource.ListItems;
						}
					}
					else if (opts.sort.IsFalse())
					{
						cb.Sorted = false;

						if (cb.DropDownStyle != ComboBoxStyle.DropDownList)
						{
							cb.AutoCompleteMode = AutoCompleteMode.None;
							cb.AutoCompleteSource = AutoCompleteSource.None;
						}
					}

					if (this is not DDL && opts.cmbsimple.HasValue)
					{
						cb.DropDownStyle = opts.cmbsimple.IsTrue() ? ComboBoxStyle.Simple : ComboBoxStyle.DropDown;
					}
				}
				else if (_control is KeysharpTextBox txt)
				{
					txt.AcceptsTab = opts.wanttab ?? false;
					txt.AcceptsReturn = opts.wantreturn ?? false;

					if (opts.wantctrla.IsFalse())
					{
						txt.PreviewKeyDown += Builtins.Gui.SuppressCtrlAPreviewKeyDown;
						txt.KeyDown += Builtins.Gui.SuppressCtrlAKeyDown;
					}
					else if (opts.wantctrla.IsTrue())
					{
						txt.PreviewKeyDown -= Builtins.Gui.SuppressCtrlAPreviewKeyDown;
						txt.KeyDown -= Builtins.Gui.SuppressCtrlAKeyDown;
					}

					if (opts.vscroll.IsTrue() && opts.hscrollamt != int.MinValue)
						txt.ScrollBars = ScrollBars.Both;
					else if (opts.vscroll.IsTrue() || txt.Multiline)
						txt.ScrollBars = ScrollBars.Vertical;
					else if (opts.hscrollamt != int.MinValue)
						txt.ScrollBars = ScrollBars.Horizontal;

					if (opts.limit != int.MinValue)
						txt.MaxLength = opts.limit;

					long val;

					if (opts.number.IsTrue())
						val = WindowsAPI.GetWindowLongPtr(txt.Handle, WindowsAPI.GWL_STYLE).ToInt64() | 0x2000;
					else
						val = WindowsAPI.GetWindowLongPtr(txt.Handle, WindowsAPI.GWL_STYLE).ToInt64() & ~0x2000;

					_ = WindowsAPI.SetWindowLongPtr(txt.Handle, WindowsAPI.GWL_STYLE, new nint(val));

					if (opts.lowercase.IsTrue())
						txt.CharacterCasing = CharacterCasing.Lower;
					else if (opts.uppercase.IsTrue())
						txt.CharacterCasing = CharacterCasing.Upper;
					else
						txt.CharacterCasing = CharacterCasing.Normal;
				}
				else if (_control is KeysharpRichEdit rtxt)
				{
					rtxt.AcceptsTab = opts.wanttab ?? false;

					if (opts.wantctrla.IsFalse())
					{
						rtxt.PreviewKeyDown += Builtins.Gui.SuppressCtrlAPreviewKeyDown;
						rtxt.KeyDown += Builtins.Gui.SuppressCtrlAKeyDown;
					}
					else if (opts.wantctrla.IsTrue())
					{
						rtxt.PreviewKeyDown -= Builtins.Gui.SuppressCtrlAPreviewKeyDown;
						rtxt.KeyDown -= Builtins.Gui.SuppressCtrlAKeyDown;
					}

					if (opts.vscroll.IsTrue() && opts.hscrollamt != int.MinValue)
						rtxt.ScrollBars = RichTextBoxScrollBars.Both;
					else if (opts.vscroll.IsTrue() || rtxt.Multiline)
						rtxt.ScrollBars = RichTextBoxScrollBars.Vertical;
					else if (opts.hscrollamt != int.MinValue)
						rtxt.ScrollBars = RichTextBoxScrollBars.Horizontal;

					if (opts.limit != int.MinValue)
						rtxt.MaxLength = opts.limit;

					long val;

					if (opts.number.IsTrue())
						val = WindowsAPI.GetWindowLongPtr(rtxt.Handle, WindowsAPI.GWL_STYLE).ToInt64() | 0x2000;
					else
						val = WindowsAPI.GetWindowLongPtr(rtxt.Handle, WindowsAPI.GWL_STYLE).ToInt64() & ~0x2000;

					_ = WindowsAPI.SetWindowLongPtr(rtxt.Handle, WindowsAPI.GWL_STYLE, new nint(val));

					if (opts.lowercase.IsTrue())
						rtxt.CharacterCasing = CharacterCasing.Lower;
					else if (opts.uppercase.IsTrue())
						rtxt.CharacterCasing = CharacterCasing.Upper;
					else
						rtxt.CharacterCasing = CharacterCasing.Normal;
				}
				else if (_control is KeysharpTrackBar tb)
				{
					if (opts.halign.HasValue && opts.halign.Value == GuiOptions.HorizontalAlignment.Center)
						tb.TickStyle = TickStyle.Both;
					else if (opts.halign.HasValue && opts.halign.Value == GuiOptions.HorizontalAlignment.Left)
						tb.TickStyle = TickStyle.TopLeft;
					else if (opts.noticks.IsTrue())
						tb.TickStyle = TickStyle.None;

					if (opts.invert.HasValue)
						tb.inverted = opts.invert.Value;

					if (opts.tickinterval != int.MinValue)
						tb.TickFrequency = opts.tickinterval;

					if (opts.line != int.MinValue)
						tb.SmallChange = opts.line;

					if (opts.page != int.MinValue)
						tb.LargeChange = opts.page;

					if (opts.thick != int.MinValue)
						_ = WindowsAPI.SendMessage(tb.Handle, WindowsAPI.TBM_SETTHUMBLENGTH, (uint)opts.thick, 0);

					if (opts.tooltip)
						_ = WindowsAPI.SendMessage(tb.Handle, WindowsAPI.TBM_SETTIPSIDE, (uint)opts.tooltipside, 0);
				}
				else if (_control is KeysharpTreeView tv)
				{
					if (opts.buttons.HasValue)
						tv.ShowPlusMinus = opts.buttons.Value;

					if (opts.rdonly.HasValue)
						tv.LabelEdit = !opts.rdonly.Value;

					if (opts.lines.HasValue)
						tv.ShowLines = opts.lines.Value;

					if (tv.LabelEdit && opts.wantf2.HasValue)
						if (opts.wantf2.IsTrue())
							tv.KeyDown += Builtins.Gui.Tv_Lv_KeyDown;
						else
							tv.KeyDown -= Builtins.Gui.Tv_Lv_KeyDown;
				}
				else if (_control is KeysharpListView lv)
				{
					if (opts.ischecked.HasValue)
						lv.CheckBoxes = opts.ischecked.Value > 0;

					if (opts.rdonly.HasValue)
						lv.LabelEdit = !opts.rdonly.Value;

					if (opts.grid.HasValue)
						lv.GridLines = opts.grid.IsTrue();

					if (opts.multiline.HasValue)
						lv.MultiSelect = opts.multiline.Value;

					if (lv.LabelEdit && opts.wantf2.HasValue)
						if (opts.wantf2.IsTrue())
							lv.KeyDown += Builtins.Gui.Tv_Lv_KeyDown;
						else
							lv.KeyDown -= Builtins.Gui.Tv_Lv_KeyDown;

					if (opts.lvview.HasValue)
						lv.View = opts.lvview.Value;

					if ((opts.addlvstyle & 0x10) == 0x10)
						lv.AllowColumnReorder = true;
					else if ((opts.remlvstyle & 0x10) == 0x10)
						lv.AllowColumnReorder = false;

					if ((opts.addlvstyle & 0x20) == 0x20)
						lv.FullRowSelect = true;
					else if ((opts.remlvstyle & 0x20) == 0x20)
						lv.FullRowSelect = false;

					if (opts.sort.IsTrue())
					{
						_ = (this as ListView)?.ClearColors();
						lv.Sorting = SortOrder.Ascending;
					}
					else if (opts.sortdesc.IsTrue())
					{
						_ = (this as ListView)?.ClearColors();
						lv.Sorting = SortOrder.Descending;
					}
					else if (opts.sort.IsFalse() || opts.sortdesc.IsFalse())//If either were reset, just set to none.
						lv.Sorting = SortOrder.None;

					if (opts.header.HasValue)
						lv.HeaderStyle = opts.header.IsFalse() ? ColumnHeaderStyle.None : ColumnHeaderStyle.Clickable;
					else if (opts.clickheader.HasValue)
						lv.HeaderStyle = opts.clickheader.IsFalse() ? ColumnHeaderStyle.Nonclickable : ColumnHeaderStyle.Clickable;
					else if (opts.sortheader.HasValue)
						lv.HeaderStyle = opts.sortheader.IsFalse() ? ColumnHeaderStyle.Nonclickable : ColumnHeaderStyle.Clickable;
				}
				else if (_control is KeysharpProgressBar pb)
				{
					if (opts.smooth.HasValue)
						pb.Style = opts.smooth.IsTrue() ? ProgressBarStyle.Continuous : ProgressBarStyle.Blocks;

					if (opts.nudlow.HasValue)
						pb.Minimum = opts.nudlow.Value;

					if (opts.nudhigh.HasValue)
						pb.Maximum = opts.nudhigh.Value;

					pb.ApplyOptions(opts.c, opts.bgcolor);
				}
				else if (_control is KeysharpTabControl tc)
				{
					if (opts.buttons.HasValue)
						tc.Appearance = opts.buttons.Value ? TabAppearance.FlatButtons : TabAppearance.Normal;

					if (opts.wordwrap.HasValue)
						tc.Multiline = opts.wordwrap.IsTrue();

					if (opts.halign.HasValue)
					{
						if (opts.halign.Value == GuiOptions.HorizontalAlignment.Left)
							tc.Alignment = TabAlignment.Left;
						else if (opts.halign.Value == GuiOptions.HorizontalAlignment.Right)
							tc.Alignment = TabAlignment.Right;
					}
					if (opts.valign.HasValue)
					{
						if (opts.valign.Value == GuiOptions.VerticalAlignment.Bottom)
							tc.Alignment = TabAlignment.Bottom;
						else if (opts.valign.Value == GuiOptions.VerticalAlignment.Top)
							tc.Alignment = TabAlignment.Top;
					}

					if (opts.bgtrans)
						tc.SetColor(Color.Transparent);
					else if (opts.bgcolor.HasValue)
						tc.SetColor(opts.bgcolor.Value);
				}
				else if (_control is KeysharpNumericUpDown nud)
				{
					if (opts.halign.HasValue)
						nud.UpDownAlign = opts.halign.Value == GuiOptions.HorizontalAlignment.Left ? LeftRightAlignment.Left : LeftRightAlignment.Right;

					if (opts.nudinc.HasValue)
						nud.Increment = opts.nudinc.Value;

					if (opts.hex.HasValue)
						nud.Hexadecimal = opts.hex.Value;

					if (opts.nudlow.HasValue)
						nud.Minimum = opts.nudlow.Value;

					if (opts.nudhigh.HasValue)
						nud.Maximum = opts.nudhigh.Value;

					nud.ThousandsSeparator = (opts.addstyle & 0x80) != 0x80;
				}
				else if (_control is KeysharpUpDown upDown)
				{
					if (opts.nudinc.HasValue)
						upDown.Increment = opts.nudinc.Value;

					if (opts.hex.HasValue)
						upDown.Hexadecimal = opts.hex.Value;

					if (opts.nudlow.HasValue || opts.nudhigh.HasValue)
						upDown.SetRange(opts.nudlow ?? upDown.Minimum, opts.nudhigh ?? upDown.Maximum);
				}

				SetContentAlignment(_control, opts);

				if (opts.bgtrans)
					_control.BackColor = Color.Transparent;
				else if (opts.bgcolor.HasValue)
				{
					_control.BackColor = opts.bgcolor.Value;

					if (_control is KeysharpButton button)
						button.UseVisualStyleBackColor = opts.bgcolor.Value == Forms.Control.DefaultBackColor;
				}

				if (opts.altsubmit.HasValue)
					AltSubmit = opts.altsubmit.Value;

				if (opts.visible.HasValue)
					_control.Visible = opts.visible.Value;

				if (opts.enabled.HasValue)
					_control.Enabled = opts.enabled.Value;

				if (opts.tabstop.HasValue)
					_control.TabStop = opts.tabstop.Value;

				if (opts.wordwrap.HasValue)
					Reflections.SafeSetProperty(_control, "WordWrap", opts.wordwrap.Value);

				if (opts.thinborder.HasValue)
					Reflections.SafeSetProperty(_control, "BorderStyle", opts.thinborder.Value ? BorderStyle.FixedSingle : BorderStyle.None);

				return DefaultObject;
			}

			[RequiresUIThread]
			public object Redraw()
			{
				ThrowIfDestroyed();

				_control.Refresh();
				return DefaultObject;
			}

			internal void _control_Click(object sender, EventArgs e)
			{
				if (!eventHandlerActive)
					return;

				if (_control is KeysharpTreeView)
				{
					//Don't report Click here: WinForms raises the generic Click before the TreeView
					//updates SelectedNode, so GetSelection() would return the previously selected item
					//(forcing the user to click twice). The Click event is reported from Tv_NodeMouseClick
					//instead, which receives the actually-clicked node directly.
				}
				else if (_control is KeysharpListView lv)
				{
					if (lv.SelectedIndices.Count > 0)
						clickHandlers.InvokeEventHandlers(this, lv.SelectedIndices[0] + 1L);
					else
						clickHandlers.InvokeEventHandlers(this, 0L);
				}
				else if (_control is KeysharpLinkLabel ll)
				{
					if (e is LinkLabelLinkClickedEventArgs lllce)
					{
						if (!ll.clickSet)
							_ = KeysharpLinkLabel.OnLinkLabelClicked(ll, lllce);
						else if (lllce.Link.LinkData is Tuple<string, string> tss)
							clickHandlers.InvokeEventHandlers(this, tss.Item1 != "" ? tss.Item1 : ll.Links.IndexOf(lllce.Link) + 1L, tss.Item2);
					}
				}
				//else if (_control is KeysharpButton)
				//{
				//  //mousecount ^= 1;//Button click events get fired twice, because we have double click and standard click enabled, so filter the second click here.
				//  //if (mousecount > 0)
				//  _ = clickHandlers.InvokeEventHandlers(this, 0L);
				//}
				else
					clickHandlers.InvokeEventHandlers(this, 0L);
			}

			/// <summary>Gets the ContextMenu item and screen position for this control.</summary>
			internal unsafe (long item, Point at) ContextMenuTarget(bool fromKeyboard, Point cursor)
			{
				var item = 0L;
				Rectangle? itemRect = null;//In the control's client coordinates.
				RECT r = default;

				switch (_control)
				{
					//The focused item, which a right-click does not move.
					case KeysharpListBox lb:
					{
						var caret = (int)WindowsAPI.SendMessage(lb.Handle, (uint)WindowsAPI.LB_GETCARETINDEX, (nint)0, (nint)0);
						item = caret + 1L;

						if (fromKeyboard && caret != -1 && (int)WindowsAPI.SendMessage(lb.Handle, (uint)WindowsAPI.LB_GETITEMRECT, (nint)caret, (nint)(&r)) != -1)
							itemRect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);

						break;
					}

					//A right-click on a row arrives as NM_RCLICK instead; see InvokeMessageHandlers().
					case KeysharpListView lv when fromKeyboard:
						if (lv.FocusedItem is ListViewItem focused)
						{
							item = focused.Index + 1L;
							itemRect = focused.GetBounds(ItemBoundsPortion.Label);
						}

						break;

					case KeysharpTreeView tv:
					{
						var node = fromKeyboard ? tv.SelectedNode : tv.GetNodeAt(tv.PointToClient(cursor));
						item = node?.Handle.ToInt64() ?? 0L;

						if (fromKeyboard && node != null)
							itemRect = node.Bounds;

						break;
					}

					case KeysharpTrackBar tb when fromKeyboard:
						_ = WindowsAPI.SendMessage(tb.Handle, WindowsAPI.TBM_GETTHUMBRECT, (nint)0, (nint)(&r));
						itemRect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
						break;

					case KeysharpStatusStrip ss when !fromKeyboard:
						if (ss.GetItemAt(ss.PointToClient(cursor)) is ToolStripItem part)
							item = ss.Items.IndexOf(part) + 1L;

						break;
				}

				if (!fromKeyboard)
					return (item, cursor);

				Rectangle screen;

				if (itemRect is Rectangle rect)
					screen = _control.RectangleToScreen(rect);
				else
				{
					_ = WindowsAPI.GetWindowRect(_control.Handle, out var w);
					screen = Rectangle.FromLTRB(w.Left, w.Top, w.Right, w.Bottom);
				}

				return (item, new Point(screen.Left, screen.Top + 2 + screen.Height / 2));
			}

			internal unsafe object InvokeMessageHandlers(ref Message m)
			{
				if (InvokeWindowMessageHandlers(ref m))
					return true;

				if ((m.Msg == WindowsAPI.WM_NOTIFY || m.Msg == WindowsAPI.WM_REFLECT + WindowsAPI.WM_NOTIFY)
					&& m.LParam != 0)
				{
					if (notifyHandlers == null && _control is not KeysharpListView)
						return DefaultObject;

					var nmhdr = *(NMHDR*)m.LParam;
					var notification = unchecked((int)nmhdr.code);

					if (notifyHandlers != null && notifyHandlers.TryGetValue(notification, out var handler))
					{
						// Custom drawing must finish before another native UI message can run.
						var score = notification == WindowsAPI.NM_CUSTOMDRAW ? 1 : 0;
						Keysharp.Internals.Flow.noUiPumpScore += score;

						try
						{
							var ret = handler?.InvokeWindowMessageHandlers(this, m.LParam.ToInt64());

							if (CallbackStop.NonEmpty(ret))
							{
								_ = ret.TryCoerceLong(out var resultCode);
								m.Result = (nint)resultCode;
								return true;
							}
						}
						finally
						{
							Keysharp.Internals.Flow.noUiPumpScore -= score;
						}
					}

					//As AHK: a right-click on a row (reflected back here) or on the header raises ContextMenu with the
					//clicked row, 0 for the header or no row, and answers TRUE so the ListView does not follow up with a
					//WM_CONTEXTMENU which would lack the row.
					if (_control is KeysharpListView && notification is (WindowsAPI.NM_RCLICK or WindowsAPI.NM_RDBLCLK)
						&& (m.Msg == WindowsAPI.WM_NOTIFY ? nmhdr.idFrom == 0 && nmhdr.hwndFrom != _control.Handle : nmhdr.hwndFrom == _control.Handle))
					{
						var row = nmhdr.hwndFrom == _control.Handle ? Marshal.ReadInt32(m.LParam, Marshal.SizeOf<NMHDR>()) + 1L : 0L;

						if (gui != null && gui.TryGetTarget(out var g) && GetCursorPos(out POINT cursor))
						{
							var client = g.form.PointToGuiClient(new Point(cursor.X, cursor.Y));
							g.form.RaiseContextMenu(this, row, true, client.X, client.Y);
						}

						m.Result = 1;
						return true;
					}
				}
				else if (m.Msg == WindowsAPI.WM_COMMAND)
				{
					if (commandHandlers != null)
					{
						var val = (int)((m.WParam.ToInt64() >> 16) & 0xFFFF);
						//Diagnostics.Debug.WriteLine($"Received WM_COMMAND {m.Msg}, with val: {val:X}, with lparam: {m.LParam.ToInt64():X}, wparam: {m.WParam.ToInt64():X}");

						if (commandHandlers.TryGetValue(val, out var handler))
						{
							var ret = handler?.InvokeSynchronousEventHandlers(this);
							_ = ret.TryCoerceLong(out var resultCode);
							m.Result = (nint)resultCode;
							return true;
						}
					}
				}

				return DefaultObject;
			}

			internal void Lv_AfterLabelEdit(object sender, LabelEditEventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpListView)
					itemEditHandlers?.InvokeEventHandlers(this, e.Item + 1L);//The documentation says to pass "item". Not really sure if that means index, or something else.
			}

			internal void Lv_ColumnClick(object sender, ColumnClickEventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpListView)
					columnClickHandlers?.InvokeEventHandlers(this, e.Column + 1L);
			}

			internal void Lv_ItemChecked(object sender, ItemCheckedEventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpListView)
					itemCheckHandlers?.InvokeEventHandlers(this, e.Item.Index + 1L, e.Item.Checked ? 1L : 0L);
			}

			internal void Lv_ItemSelectionChanged(object sender, ListViewItemSelectionChangedEventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpListView)
					selectedItemChangedHandlers?.InvokeEventHandlers(this, e.Item.Index + 1L, e.Item.Selected ? 1L : 0L);
			}

			internal void Ss_ItemClicked(object sender, ToolStripItemClickedEventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpStatusStrip ss)
					clickHandlers?.InvokeEventHandlers(this, ss.Items.IndexOf(e.ClickedItem) + 1L);
			}

			internal void Tv_AfterCheck(object sender, TreeViewEventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpTreeView)
					itemCheckHandlers?.InvokeEventHandlers(this, e.Node.Handle.ToInt64(), e.Node.Checked ? 1L : 0L);
			}

			internal void Tv_AfterExpand(object sender, TreeViewEventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpTreeView)
					itemExpandHandlers?.InvokeEventHandlers(this, e.Node.Handle.ToInt64(), e.Node.IsExpanded ? 1L : 0L);
			}

			internal void Tv_AfterLabelEdit(object sender, NodeLabelEditEventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpTreeView)
					itemEditHandlers?.InvokeEventHandlers(this, e.Node.Handle.ToInt64());
			}

			internal void Tv_AfterSelect(object sender, TreeViewEventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpTreeView)
					selectedItemChangedHandlers?.InvokeEventHandlers(this, e.Node.Handle.ToInt64());
			}

			internal void Tv_NodeMouseClick(object sender, TreeNodeMouseClickEventArgs e)
			{
				//This is the AHK "Click" event: report the node that was actually clicked. e.Node is the
				//clicked node regardless of the (not-yet-updated) selection, so a single click works.
				if (eventHandlerActive && _control is KeysharpTreeView tv && e.Button == MouseButtons.Left && e.Node != null)
				{
					//WinForms raises NodeMouseClick before it commits the new selection (AfterSelect runs
					//afterward), so the control would still be showing the previously selected node while
					//this handler runs - causing a visible flicker (old node, then clicked node). Commit
					//the clicked node first so the selection visual and ItemSelect happen before Click,
					//matching AutoHotkey's mouse-down-selects-first ordering.
					if (tv.SelectedNode != e.Node)
						tv.SelectedNode = e.Node;

					clickHandlers?.InvokeEventHandlers(this, e.Node.Handle.ToInt64());
				}
			}

			internal void Txt_TextChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpTextBox or KeysharpRichEdit)
					changeHandlers?.InvokeEventHandlers(this, 0L);
			}
		}

	}
}
#endif
