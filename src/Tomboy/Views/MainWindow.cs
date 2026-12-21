using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Gdk;
using Gtk;
using Tomboy.Models;
using Tomboy.Services;

namespace Tomboy.Views
{
    public class MainWindow : Gtk.Window
    {
        private List<NoteItem> allNotes = new();
        private ListStore notesListStore;
        private TreeView notesTreeView;
        private ListStore notebookStore;
        private TreeView notebookTreeView;
        private Entry searchEntry;
        private Statusbar statusBar;

        private string currentNotebookFilter = "All Notes";
        private bool isRefreshingNotebooks = false;
        private readonly HashSet<string> knownNotebooks = new(StringComparer.OrdinalIgnoreCase);

        private int clickX;
        private int clickY;
        private static readonly TargetEntry[] dragTargets = new TargetEntry[] {
            new TargetEntry("text/uri-list", TargetFlags.App, 1),
            new TargetEntry("text/plain", TargetFlags.App, 2)
        };

        private Pixbuf? allNotesIcon;
        private Pixbuf? unfiledNotesIcon;
        private Pixbuf? notebookIcon;
        private Pixbuf? noteIcon;

        public MainWindow() : base(Gtk.WindowType.Toplevel)
        {
            Instance = this;
            Title = "Search All Notes";
            SetDefaultSize(820, 540);
            SetPosition(WindowPosition.Center);

            // Load Tomboy Icons
            allNotesIcon = IconService.GetIcon("filter-note-all", 22);
            unfiledNotesIcon = IconService.GetIcon("filter-note-unfiled", 22);
            notebookIcon = IconService.GetIcon("notebook", 22);
            noteIcon = IconService.GetIcon("tomboy", 22) ?? IconService.GetIcon("note", 22);

            var tomboyAppIcon = IconService.GetIcon("tomboy", 48) ?? IconService.GetIcon("tomboy", 22);
            if (tomboyAppIcon != null)
            {
                Icon = tomboyAppIcon;
            }

            var mainVBox = new VBox(false, 0);

            // 1. Classic Tomboy MenuBar: File, Edit, Tools, Help
            var menuBar = CreateMenuBar();
            mainVBox.PackStart(menuBar, false, false, 0);

            // 2. Toolbar
            var toolbar = new Toolbar();
            
            var newNoteBtn = new ToolButton(Stock.New) { Label = "New Note", TooltipText = "Create New Note (Ctrl+N)" };
            newNoteBtn.Clicked += OnNewNoteClicked;
            toolbar.Insert(newNoteBtn, -1);

            var refreshBtn = new ToolButton(Stock.Refresh) { Label = "Refresh", TooltipText = "Refresh Notes List (F5 / Ctrl+R)" };
            refreshBtn.Clicked += (s, e) => RefreshNotes();
            toolbar.Insert(refreshBtn, -1);

            toolbar.Insert(new SeparatorToolItem(), -1);

            Pixbuf? syncIcon = IconService.GetIcon("network-transmit-receive", 22) ?? 
                               IconService.GetIcon("drive-harddisk", 22) ??
                               IconService.GetIcon("network-server", 22);
            ToolButton syncBtn;
            if (syncIcon != null)
            {
                syncBtn = new ToolButton(new Image(syncIcon), "Sync") { TooltipText = "Synchronize Notes (Ctrl+S)" };
            }
            else
            {
                syncBtn = new ToolButton(Stock.Network) { Label = "Sync", TooltipText = "Synchronize Notes (Ctrl+S)" };
            }
            syncBtn.Clicked += (s, e) => OnSyncAction();
            toolbar.Insert(syncBtn, -1);

            var deleteBtn = new ToolButton(Stock.Delete) { Label = "Delete", TooltipText = "Delete Selected Note" };
            deleteBtn.Clicked += OnDeleteClicked;
            toolbar.Insert(deleteBtn, -1);

            mainVBox.PackStart(toolbar, false, false, 0);

            // 3. Main HPaned: Sidebar & Content Area
            var hpaned = new HPaned();
            hpaned.Position = 230;

            // Sidebar: Notebooks with Icons
            var sidebarVBox = new VBox(false, 6) { BorderWidth = 6 };
            sidebarVBox.PackStart(new Label("<b>NOTEBOOKS</b>") { UseMarkup = true, Xalign = 0 }, false, false, 0);

            notebookStore = new ListStore(typeof(Pixbuf), typeof(string), typeof(bool)); // Pixbuf, Name, IsSpecial
            notebookTreeView = new TreeView(notebookStore);
            notebookTreeView.HeadersVisible = false;

            var nbColumn = new TreeViewColumn();
            var nbPixbufCell = new CellRendererPixbuf();
            nbColumn.PackStart(nbPixbufCell, false);
            nbColumn.AddAttribute(nbPixbufCell, "pixbuf", 0);

            var nbTextCell = new CellRendererText();
            nbColumn.PackStart(nbTextCell, true);
            nbColumn.SetCellDataFunc(nbTextCell, new TreeCellDataFunc((col, cell, model, iter) => {
                var crt = (CellRendererText)cell;
                string name = (string)model.GetValue(iter, 1);
                bool isSpecial = (bool)model.GetValue(iter, 2);
                if (isSpecial)
                {
                    crt.Markup = $"<span weight='bold'>{GLib.Markup.EscapeText(name)}</span>";
                }
                else
                {
                    crt.Text = name;
                }
            }));
            notebookTreeView.AppendColumn(nbColumn);

            notebookTreeView.Selection.Changed += OnNotebookSelectionChanged;
            notebookTreeView.ButtonPressEvent += OnNotebookTreeButtonPress;
            notebookTreeView.KeyPressEvent += (o, args) => {
                if (args.Event.Key == Gdk.Key.F2)
                {
                    if (notebookTreeView.Selection.GetSelected(out TreeIter iter))
                    {
                        string nbName = (string)notebookStore.GetValue(iter, 1);
                        bool isSpecial = (bool)notebookStore.GetValue(iter, 2);
                        if (!isSpecial)
                        {
                            PromptRenameNotebook(nbName);
                            args.RetVal = true;
                        }
                    }
                }
            };

            var scrollNb = new ScrolledWindow();
            scrollNb.Add(notebookTreeView);
            sidebarVBox.PackStart(scrollNb, true, true, 0);

            var newNbBtn = new Button("➕ New Notebook");
            newNbBtn.Clicked += OnNewNotebookClicked;
            sidebarVBox.PackEnd(newNbBtn, false, false, 0);

            hpaned.Pack1(sidebarVBox, false, false);

            // Right: Search & Notes List with Icons
            var rightVBox = new VBox(false, 6) { BorderWidth = 6 };
            searchEntry = new Entry() { PlaceholderText = "🔍 Search all notes..." };
            searchEntry.Changed += (s, e) => ApplyFilterSafely();
            rightVBox.PackStart(searchEntry, false, false, 0);

            notesListStore = new ListStore(typeof(Pixbuf), typeof(string), typeof(string), typeof(string), typeof(NoteItem)); // Pixbuf, Title, Notebook, Date, NoteItem
            notesTreeView = new TreeView(notesListStore);
            notesTreeView.HeadersVisible = true;
            notesTreeView.Selection.Mode = SelectionMode.Multiple;
            notesTreeView.RubberBanding = true;

            // Note Title Column with Note Icon
            var titleCol = new TreeViewColumn { Title = "Note", Expand = true, Resizable = true, MinWidth = 150 };
            var notePixCell = new CellRendererPixbuf();
            titleCol.PackStart(notePixCell, false);
            titleCol.AddAttribute(notePixCell, "pixbuf", 0);

            var noteTitleCell = new CellRendererText { Ellipsize = Pango.EllipsizeMode.End };
            titleCol.PackStart(noteTitleCell, true);
            titleCol.AddAttribute(noteTitleCell, "text", 1);
            notesTreeView.AppendColumn(titleCol);

            // Notebook Column
            var nbCol = new TreeViewColumn { Title = "Notebook", Resizable = true };
            var nbCell = new CellRendererText { Ellipsize = Pango.EllipsizeMode.End };
            nbCol.PackStart(nbCell, true);
            nbCol.AddAttribute(nbCell, "text", 2);
            notesTreeView.AppendColumn(nbCol);

            // Last Changed Date Column (Left Aligned)
            var dateCol = new TreeViewColumn { Title = "Last Changed", Resizable = false, Alignment = 0.0f };
            var dateCell = new CellRendererText { Xalign = 0.0f };
            dateCol.PackStart(dateCell, true);
            dateCol.AddAttribute(dateCell, "text", 3);
            notesTreeView.AppendColumn(dateCol);

            titleCol.SortColumnId = 1;
            nbCol.SortColumnId = 2;
            dateCol.SortColumnId = 3;

            notesListStore.SetSortFunc(1, (model, a, b) => {
                var noteA = (NoteItem)model.GetValue(a, 4);
                var noteB = (NoteItem)model.GetValue(b, 4);
                if (noteA == null || noteB == null) return 0;
                return string.Compare(noteA.Title, noteB.Title, StringComparison.CurrentCultureIgnoreCase);
            });

            notesListStore.SetSortFunc(2, (model, a, b) => {
                var noteA = (NoteItem)model.GetValue(a, 4);
                var noteB = (NoteItem)model.GetValue(b, 4);
                if (noteA == null || noteB == null) return 0;
                return string.Compare(noteA.Notebook, noteB.Notebook, StringComparison.CurrentCultureIgnoreCase);
            });

            notesListStore.SetSortFunc(3, (model, a, b) => {
                var noteA = (NoteItem)model.GetValue(a, 4);
                var noteB = (NoteItem)model.GetValue(b, 4);
                if (noteA == null || noteB == null) return 0;
                return DateTime.Compare(noteA.LastChangeDate, noteB.LastChangeDate);
            });

            notesTreeView.RowActivated += OnNoteRowActivated;
            notesTreeView.ButtonPressEvent += OnNotesTreeButtonPress;
            notesTreeView.MotionNotifyEvent += OnNotesTreeMotionNotify;
            notesTreeView.ButtonReleaseEvent += OnNotesTreeButtonRelease;
            notesTreeView.KeyPressEvent += (o, args) => {
                if (args.Event.Key == Gdk.Key.Delete)
                {
                    OnDeleteClicked(o, EventArgs.Empty);
                    args.RetVal = true;
                }
                else if (args.Event.Key == Gdk.Key.Return || args.Event.Key == Gdk.Key.KP_Enter)
                {
                    var selected = GetSelectedNotes();
                    if (selected.Count > 0)
                    {
                        foreach (var n in selected)
                        {
                            OpenNoteWindow(n, initialSearchText: SearchText);
                        }
                        args.RetVal = true;
                    }
                }
            };

            // Setup Drag-and-Drop: Dragging notes into notebooks
            notesTreeView.EnableModelDragSource(
                Gdk.ModifierType.Button1Mask,
                dragTargets,
                Gdk.DragAction.Move
            );
            notesTreeView.DragDataGet += OnNotesTreeDragDataGet;

            Gtk.Drag.DestSet(
                notebookTreeView,
                DestDefaults.All,
                dragTargets,
                Gdk.DragAction.Move
            );
            notebookTreeView.DragMotion += OnNotebookTreeDragMotion;
            notebookTreeView.DragLeave += OnNotebookTreeDragLeave;
            notebookTreeView.DragDataReceived += OnNotebookTreeDragDataReceived;

            var scrollNotes = new ScrolledWindow();
            scrollNotes.Add(notesTreeView);
            rightVBox.PackStart(scrollNotes, true, true, 0);

            hpaned.Pack2(rightVBox, true, false);
            mainVBox.PackStart(hpaned, true, true, 0);

            // 4. Status Bar (Tomboy Note Count Info)
            statusBar = new Statusbar();
            mainVBox.PackStart(statusBar, false, false, 0);

            Add(mainVBox);
            mainVBox.ShowAll();

            RefreshNotes();
            SelectAllNotesNotebook();
            searchEntry.GrabFocus();

            SyncService.SyncCompleted += () => RefreshNotes();
        }

        public new void Present()
        {
            base.Present();
            SelectAllNotesNotebook();
            searchEntry.GrabFocus();
            searchEntry.SelectRegion(0, -1);
            GLib.Timeout.Add(50, () => {
                if (searchEntry != null && searchEntry.Handle != IntPtr.Zero)
                {
                    searchEntry.GrabFocus();
                    searchEntry.SelectRegion(0, -1);
                }
                return false;
            });
        }

        protected override void OnShown()
        {
            base.OnShown();
            SelectAllNotesNotebook();
            searchEntry.GrabFocus();
            searchEntry.SelectRegion(0, -1);
            GLib.Timeout.Add(50, () => {
                if (searchEntry != null && searchEntry.Handle != IntPtr.Zero)
                {
                    searchEntry.GrabFocus();
                    searchEntry.SelectRegion(0, -1);
                }
                return false;
            });
        }

        public void SelectAllNotesNotebook()
        {
            currentNotebookFilter = "All Notes";
            if (notebookStore != null && notebookStore.GetIterFirst(out TreeIter firstIter))
            {
                notebookTreeView.Selection.SelectIter(firstIter);
                var path = notebookStore.GetPath(firstIter);
                if (path != null)
                {
                    notebookTreeView.SetCursor(path, null, false);
                }
            }
            ApplyFilterSafely();
        }

        protected override bool OnDeleteEvent(Gdk.Event ev)
        {
            // Intercept window close button (X) to hide instead of destroying native GTK widget
            Hide();
            return true;
        }

        protected override bool OnKeyPressEvent(Gdk.EventKey ev)
        {
            if (ev.Key == Gdk.Key.F5 || (ev.Key == Gdk.Key.r && (ev.State & ModifierType.ControlMask) != 0))
            {
                RefreshNotes();
                return true;
            }
            if (ev.Key == Gdk.Key.s && (ev.State & ModifierType.ControlMask) != 0)
            {
                OnSyncAction();
                return true;
            }
            return base.OnKeyPressEvent(ev);
        }

        private MenuBar CreateMenuBar()
        {
            var menuBar = new MenuBar();

            // --- 1. File Menu ---
            var fileMenuItem = new MenuItem("_File");
            var fileMenu = new Menu();

            var newNoteItem = new MenuItem("📝 _New Note");
            newNoteItem.Activated += OnNewNoteClicked;
            fileMenu.Append(newNoteItem);

            var refreshItem = new MenuItem("🔄 _Refresh Notes");
            refreshItem.Activated += (s, e) => RefreshNotes();
            fileMenu.Append(refreshItem);

            var syncItem = new MenuItem("🗄️ _Sync Notes");
            syncItem.Activated += (s, e) => OnSyncAction();
            fileMenu.Append(syncItem);

            fileMenu.Append(new SeparatorMenuItem());

            var closeItem = new MenuItem("❌ _Close");
            closeItem.Activated += (s, e) => Hide();
            fileMenu.Append(closeItem);

            var quitItem = new MenuItem("🚪 _Quit Tomboy");
            quitItem.Activated += (s, e) => Application.Quit();
            fileMenu.Append(quitItem);

            fileMenuItem.Submenu = fileMenu;
            menuBar.Append(fileMenuItem);

            // --- 2. Edit Menu ---
            var editMenuItem = new MenuItem("_Edit");
            var editMenu = new Menu();

            var deleteItem = new MenuItem("🗑️ _Delete Note");
            deleteItem.Activated += OnDeleteClicked;
            editMenu.Append(deleteItem);

            var exportItem = new MenuItem("🌐 輸出選取筆記為 HTML(_E)...");
            exportItem.Activated += OnExportSelectedNoteToHtml;
            editMenu.Append(exportItem);

            editMenu.Append(new SeparatorMenuItem());

            var prefItem = new MenuItem("⚙️ 偏好設定(_P)");
            prefItem.Activated += (s, e) => new PreferencesWindow(this).ShowAll();
            editMenu.Append(prefItem);

            editMenuItem.Submenu = editMenu;
            menuBar.Append(editMenuItem);

            // --- 3. Tools Menu ---
            var toolsMenuItem = new MenuItem("_Tools");
            var toolsMenu = new Menu();

            var exportAllItem = new MenuItem("🌐 輸出所有筆記為 HTML...");
            exportAllItem.Activated += (s, e) => HtmlExportService.PromptExportAllNotes(allNotes, this);
            toolsMenu.Append(exportAllItem);

            var exportNotebookItem = new MenuItem("🌐 輸出目前分類筆記為 HTML...");
            exportNotebookItem.Activated += (s, e) => {
                var notesInNb = GetCurrentFilteredNotes();
                HtmlExportService.PromptExportAllNotes(notesInNb, this, currentNotebookFilter);
            };
            toolsMenu.Append(exportNotebookItem);

            toolsMenu.Append(new SeparatorMenuItem());

            var openDirItem = new MenuItem("📂 _Open Notes Folder");
            openDirItem.Activated += (s, e) => {
                try { Process.Start(new ProcessStartInfo(NoteStorage.NoteDirectory) { UseShellExecute = true }); } catch { }
            };
            toolsMenu.Append(openDirItem);

            toolsMenuItem.Submenu = toolsMenu;
            menuBar.Append(toolsMenuItem);

            // --- 4. Help Menu ---
            var helpMenuItem = new MenuItem("_Help");
            var helpMenu = new Menu();

            var aboutItem = new MenuItem("ℹ _About Tomboy");
            aboutItem.Activated += (s, e) => {
                var about = new AboutDialog
                {
                    ProgramName = "Tomboy Notes",
                    Version = "2.0.0",
                    Comments = "Classic desktop note-taking application ported to .NET 10 and GTK3.",
                    Website = "https://wiki.gnome.org/Apps/Tomboy"
                };
                about.Run();
                about.Hide();
                about.Dispose();
            };
            helpMenu.Append(aboutItem);

            helpMenuItem.Submenu = helpMenu;
            menuBar.Append(helpMenuItem);

            return menuBar;
        }

        public string? SearchText
        {
            get
            {
                if (searchEntry == null || searchEntry.Handle == IntPtr.Zero)
                    return null;
                string text = searchEntry.Text?.Trim() ?? string.Empty;
                return string.IsNullOrEmpty(text) ? null : text;
            }
            set
            {
                if (searchEntry != null && searchEntry.Handle != IntPtr.Zero)
                {
                    searchEntry.Text = value ?? string.Empty;
                }
            }
        }

        public void SetSearchText(string text)
        {
            searchEntry.Text = text;
            ApplyFilterSafely();
        }

        public void RefreshNotes()
        {
            if (isRefreshingNotebooks) return;

            isRefreshingNotebooks = true;
            try
            {
                string targetFilter = currentNotebookFilter;
                allNotes = NoteStorage.LoadAllNotes();

                knownNotebooks.Clear();
                foreach (var n in allNotes)
                {
                    if (!string.IsNullOrWhiteSpace(n.Notebook))
                        knownNotebooks.Add(n.Notebook);
                }

                notebookStore.Clear();
                notebookStore.AppendValues(allNotesIcon, "All Notes", true);
                notebookStore.AppendValues(unfiledNotesIcon, "Unfiled Notes", true);

                var sortedNbs = knownNotebooks.OrderBy(b => b, StringComparer.CurrentCultureIgnoreCase).ToList();
                foreach (var nb in sortedNbs)
                {
                    notebookStore.AppendValues(notebookIcon, nb, false);
                }

                // Maintain current selection or default to All Notes
                bool foundSelection = false;
                if (notebookStore.GetIterFirst(out TreeIter iter))
                {
                    do
                    {
                        string name = (string)notebookStore.GetValue(iter, 1);
                        if (string.Equals(name, targetFilter, StringComparison.OrdinalIgnoreCase))
                        {
                            notebookTreeView.Selection.SelectIter(iter);
                            var path = notebookStore.GetPath(iter);
                            if (path != null)
                            {
                                notebookTreeView.SetCursor(path, null, false);
                            }
                            currentNotebookFilter = name;
                            foundSelection = true;
                            break;
                        }
                    } while (notebookStore.IterNext(ref iter));

                    if (!foundSelection && notebookStore.GetIterFirst(out TreeIter firstIter))
                    {
                        currentNotebookFilter = "All Notes";
                        notebookTreeView.Selection.SelectIter(firstIter);
                        var path = notebookStore.GetPath(firstIter);
                        if (path != null)
                        {
                            notebookTreeView.SetCursor(path, null, false);
                        }
                    }
                }
            }
            finally
            {
                isRefreshingNotebooks = false;
            }

            ApplyFilterSafely();
        }

        private bool MatchesFilter(NoteItem note, string query, string notebookFilter)
        {
            if (note.Tags.Contains("system:template")) return false;

            if (notebookFilter == "Unfiled Notes")
            {
                if (!string.IsNullOrWhiteSpace(note.Notebook)) return false;
            }
            else if (notebookFilter != "All Notes" && !string.IsNullOrEmpty(notebookFilter))
            {
                if (!string.Equals(note.Notebook, notebookFilter, StringComparison.OrdinalIgnoreCase)) return false;
            }

            if (!string.IsNullOrEmpty(query))
            {
                var terms = query.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (terms.Length > 0)
                {
                    if (!terms.All(term =>
                        note.Title.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        note.TextContent.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public void OnNoteSaved(NoteItem savedNote)
        {
            if (savedNote == null || isRefreshingNotebooks) return;

            // 1. Synchronize or insert into internal allNotes
            var existing = allNotes.FirstOrDefault(n => n.Guid == savedNote.Guid);
            if (existing == null)
            {
                allNotes.Add(savedNote);
            }
            else if (!object.ReferenceEquals(existing, savedNote))
            {
                existing.Title = savedNote.Title;
                existing.Notebook = savedNote.Notebook;
                existing.LastChangeDate = savedNote.LastChangeDate;
                existing.LastMetadataChangeDate = savedNote.LastMetadataChangeDate;
                existing.XmlContent = savedNote.XmlContent;
            }

            // 2. Check if a new notebook was introduced
            if (!string.IsNullOrWhiteSpace(savedNote.Notebook) && knownNotebooks.Add(savedNote.Notebook))
            {
                notebookStore?.AppendValues(notebookIcon, savedNote.Notebook, false);
            }

            // 3. Update in notesListStore incrementally without reloading all notes from disk
            if (notesListStore == null || notesTreeView == null) return;

            string query = searchEntry?.Text?.Trim().ToLower() ?? string.Empty;
            bool matches = MatchesFilter(savedNote, query, currentNotebookFilter);

            bool foundInList = false;
            if (notesListStore.GetIterFirst(out TreeIter iter))
            {
                do
                {
                    var item = notesListStore.GetValue(iter, 4) as NoteItem;
                    if (item != null && item.Guid == savedNote.Guid)
                    {
                        foundInList = true;
                        if (matches)
                        {
                            string displayDate = GetPrettyPrintDate(savedNote.LastChangeDate, true);
                            notesListStore.SetValue(iter, 1, savedNote.Title);
                            notesListStore.SetValue(iter, 2, string.IsNullOrEmpty(savedNote.Notebook) ? "-" : savedNote.Notebook);
                            notesListStore.SetValue(iter, 3, displayDate);
                            notesListStore.SetValue(iter, 4, savedNote);
                        }
                        else
                        {
                            notesListStore.Remove(ref iter);
                        }
                        break;
                    }
                } while (notesListStore.IterNext(ref iter));
            }

            if (!foundInList && matches)
            {
                string displayDate = GetPrettyPrintDate(savedNote.LastChangeDate, true);
                notesListStore.AppendValues(noteIcon, savedNote.Title, string.IsNullOrEmpty(savedNote.Notebook) ? "-" : savedNote.Notebook, displayDate, savedNote);
            }
        }

        private void ApplyFilterSafely()
        {
            if (notesTreeView == null || notesListStore == null) return;

            notesTreeView.Model = null;
            notesListStore.Clear();

            string query = searchEntry.Text?.Trim().ToLower() ?? string.Empty;
            IEnumerable<NoteItem> querySet = allNotes.Where(n => MatchesFilter(n, query, currentNotebookFilter));

            int count = 0;
            foreach (var note in querySet)
            {
                string displayDate = GetPrettyPrintDate(note.LastChangeDate, true);
                notesListStore.AppendValues(noteIcon, note.Title, string.IsNullOrEmpty(note.Notebook) ? "-" : note.Notebook, displayDate, note);
                count++;
            }

            notesTreeView.Model = notesListStore;

            // Update Tomboy Status Bar Count
            if (statusBar != null)
            {
                statusBar.Pop(0);
                if (!string.IsNullOrEmpty(query))
                {
                    string matchText = count == 1 ? "Matches: 1 note" : $"Matches: {count} notes";
                    statusBar.Push(0, matchText);
                }
                else
                {
                    string totalText = count == 1 ? "Total: 1 note" : $"Total: {count} notes";
                    statusBar.Push(0, totalText);
                }
            }
        }

        public static string GetPrettyPrintDate(DateTime date, bool showTime)
        {
            if (date == DateTime.MinValue)
                return "無日期";

            DateTime now = DateTime.Now;
            string shortTime = date.ToShortTimeString();
            bool isZh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

            if (date.Date == now.Date)
            {
                return showTime ? (isZh ? $"今天, {shortTime}" : $"Today, {shortTime}") : (isZh ? "今天" : "Today");
            }
            if (date.Date == now.Date.AddDays(-1))
            {
                return showTime ? (isZh ? $"昨天, {shortTime}" : $"Yesterday, {shortTime}") : (isZh ? "昨天" : "Yesterday");
            }
            int daysAgo = (int)(now.Date - date.Date).TotalDays;
            if (daysAgo >= 2 && daysAgo <= 6)
            {
                return showTime
                    ? (isZh ? $"{daysAgo} 天前，{shortTime}" : $"{daysAgo} days ago, {shortTime}")
                    : (isZh ? $"{daysAgo} 天前" : $"{daysAgo} days ago");
            }
            if (date.Date == now.Date.AddDays(1))
            {
                return showTime ? (isZh ? $"明天, {shortTime}" : $"Tomorrow, {shortTime}") : (isZh ? "明天" : "Tomorrow");
            }
            int daysAhead = (int)(date.Date - now.Date).TotalDays;
            if (daysAhead >= 2 && daysAhead <= 6)
            {
                return showTime
                    ? (isZh ? $"{daysAhead} 天內，{shortTime}" : $"In {daysAhead} days, {shortTime}")
                    : (isZh ? $"{daysAhead} 天內" : $"In {daysAhead} days");
            }
            if (date.Year == now.Year)
            {
                return showTime
                    ? (isZh ? date.ToString("M月d日，HH:mm") : date.ToString("MMM d, HH:mm"))
                    : (isZh ? date.ToString("M月d日") : date.ToString("MMM d"));
            }
            return showTime
                ? (isZh ? date.ToString("yyyy年M月d日，HH:mm") : date.ToString("MMM d yyyy, HH:mm"))
                : (isZh ? date.ToString("yyyy年M月d日") : date.ToString("MMM d yyyy"));
        }

        private void OnNotebookSelectionChanged(object? sender, EventArgs e)
        {
            if (isRefreshingNotebooks) return;

            if (notebookTreeView.Selection.GetSelected(out TreeIter iter))
            {
                currentNotebookFilter = (string)notebookStore.GetValue(iter, 1);
                ApplyFilterSafely();
            }
        }

        private void OnNewNotebookClicked(object? sender, EventArgs e)
        {
            var dlg = new Dialog("New Notebook", this, DialogFlags.Modal);
            dlg.SetDefaultSize(300, 120);

            var entry = new Entry();
            dlg.ContentArea.PackStart(new Label("Notebook Name:"), false, false, 4);
            dlg.ContentArea.PackStart(entry, false, false, 4);
            dlg.AddButton("Create", ResponseType.Accept);
            dlg.AddButton("Cancel", ResponseType.Cancel);
            dlg.ShowAll();

            if (dlg.Run() == (int)ResponseType.Accept && !string.IsNullOrWhiteSpace(entry.Text))
            {
                string nbName = entry.Text.Trim();
                GetOrCreateNotebookTemplate(nbName);
                currentNotebookFilter = nbName;
                RefreshNotes();
            }

            dlg.Hide();
            dlg.Dispose();
        }

        [GLib.ConnectBefore]
        private void OnNotebookTreeButtonPress(object o, ButtonPressEventArgs args)
        {
            if (args.Event.Button == 3) // Right-click context menu
            {
                if (notebookTreeView.GetDestRowAtPos((int)args.Event.X, (int)args.Event.Y, out TreePath path, out _))
                {
                    notebookTreeView.Selection.SelectPath(path);
                    notebookTreeView.SetCursor(path, null, false);

                    if (notebookStore.GetIter(out TreeIter iter, path))
                    {
                        string nbName = (string)notebookStore.GetValue(iter, 1);
                        bool isSpecial = (bool)notebookStore.GetValue(iter, 2);

                        var menu = new Menu();

                        var newNoteInNb = new MenuItem($"➕ 在「{GLib.Markup.EscapeText(nbName)}」建立新筆記");
                        newNoteInNb.Activated += (s, e) => {
                            CreateNewNoteInNotebook(isSpecial ? null : nbName);
                        };
                        menu.Append(newNoteInNb);

                        if (!isSpecial)
                        {
                            var openTmplItem = new MenuItem("📝 開啟範本筆記(_O)...");
                            openTmplItem.Activated += (s, e) => {
                                var tmpl = GetOrCreateNotebookTemplate(nbName);
                                OpenNoteWindow(tmpl);
                            };
                            menu.Append(openTmplItem);

                            menu.Append(new SeparatorMenuItem());

                            var renameNbItem = new MenuItem("✏️ 更改名稱(_R)...");
                            renameNbItem.Activated += (s, e) => PromptRenameNotebook(nbName);
                            menu.Append(renameNbItem);

                            var deleteNbItem = new MenuItem($"🗑️ 刪除筆記本「{GLib.Markup.EscapeText(nbName)}」");
                            deleteNbItem.Activated += (s, e) => PromptDeleteNotebook(nbName);
                            menu.Append(deleteNbItem);
                        }

                        menu.ShowAll();
                        menu.Popup();
                    }
                }
            }
        }

        private void PromptRenameNotebook(string oldNbName)
        {
            if (string.IsNullOrWhiteSpace(oldNbName) ||
                string.Equals(oldNbName, "All Notes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(oldNbName, "Unfiled Notes", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            bool isZh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

            var dlg = new Dialog(isZh ? "更改筆記本名稱" : "Rename Notebook", this, DialogFlags.Modal);
            dlg.SetDefaultSize(320, 130);

            var entry = new Entry(oldNbName);
            entry.ActivatesDefault = true;

            dlg.ContentArea.PackStart(new Label(isZh ? "筆記本名稱：" : "Notebook Name:") { Xalign = 0 }, false, false, 4);
            dlg.ContentArea.PackStart(entry, false, false, 4);
            dlg.AddButton(isZh ? "取消" : "Cancel", ResponseType.Cancel);
            var okBtn = (Button)dlg.AddButton(isZh ? "確定" : "OK", ResponseType.Accept);
            okBtn.CanDefault = true;
            dlg.Default = okBtn;
            dlg.ShowAll();

            entry.SelectRegion(0, entry.Text.Length);
            entry.GrabFocus();

            int resp = dlg.Run();
            string newName = entry.Text?.Trim() ?? string.Empty;
            dlg.Hide();
            dlg.Dispose();

            if (resp != (int)ResponseType.Accept)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(newName))
            {
                var errDlg = new MessageDialog(this, DialogFlags.Modal, MessageType.Warning, ButtonsType.Ok,
                    isZh ? "筆記本名稱不能為空。" : "Notebook name cannot be empty.");
                errDlg.Run();
                errDlg.Hide();
                errDlg.Dispose();
                return;
            }

            if (string.Equals(newName, "All Notes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(newName, "Unfiled Notes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(newName, "(None)", StringComparison.OrdinalIgnoreCase))
            {
                var errDlg = new MessageDialog(this, DialogFlags.Modal, MessageType.Warning, ButtonsType.Ok,
                    isZh ? "此名稱為保留名稱，無法使用。" : "This notebook name is reserved.");
                errDlg.Run();
                errDlg.Hide();
                errDlg.Dispose();
                return;
            }

            if (string.Equals(newName, oldNbName, StringComparison.Ordinal))
            {
                return;
            }

            if (!string.Equals(newName, oldNbName, StringComparison.OrdinalIgnoreCase) &&
                (knownNotebooks.Contains(newName) || allNotes.Any(n => string.Equals(n.Notebook, newName, StringComparison.OrdinalIgnoreCase))))
            {
                var errDlg = new MessageDialog(this, DialogFlags.Modal, MessageType.Warning, ButtonsType.Ok,
                    isZh ? $"已存在名為「{GLib.Markup.EscapeText(newName)}」的筆記本。" : $"A notebook named '{GLib.Markup.EscapeText(newName)}' already exists.");
                errDlg.Run();
                errDlg.Hide();
                errDlg.Dispose();
                return;
            }

            // 1. Update knownNotebooks
            knownNotebooks.Remove(oldNbName);
            knownNotebooks.Add(newName);

            // 2. Update all notes under oldNbName
            var affectedNotes = allNotes.Where(n => string.Equals(n.Notebook, oldNbName, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var note in affectedNotes)
            {
                note.SetNotebook(newName);
                if (note.Tags.Contains("system:template"))
                {
                    if (note.Title.Contains(oldNbName))
                    {
                        string safeOld = System.Security.SecurityElement.Escape(note.Title);
                        string updatedTitle = note.Title.Replace(oldNbName, newName);
                        string safeNew = System.Security.SecurityElement.Escape(updatedTitle);
                        note.Title = updatedTitle;
                        if (!string.IsNullOrEmpty(note.XmlContent))
                        {
                            note.XmlContent = note.XmlContent.Replace($"<note-title>{safeOld}</note-title>", $"<note-title>{safeNew}</note-title>");
                        }
                    }
                }
                note.LastMetadataChangeDate = DateTime.Now;
                note.Save(NoteStorage.NoteDirectory);
            }

            // 3. Update current filter if it was the renamed notebook
            if (string.Equals(currentNotebookFilter, oldNbName, StringComparison.OrdinalIgnoreCase))
            {
                currentNotebookFilter = newName;
            }

            // 4. Update any open NoteWindow instances
            foreach (var kvp in openNoteWindows)
            {
                if (kvp.Value != null && kvp.Value.Handle != IntPtr.Zero)
                {
                    kvp.Value.ReloadAvailableNotebooks(knownNotebooks, kvp.Value.NoteItem?.Notebook);
                }
            }

            // 5. Refresh notes list and notebook sidebar
            RefreshNotes();
        }

        private void PromptDeleteNotebook(string nbName)
        {
            var msg = new MessageDialog(
                this,
                DialogFlags.Modal,
                MessageType.Question,
                ButtonsType.None,
                $"確定要刪除筆記本「{GLib.Markup.EscapeText(nbName)}」嗎？\n此筆記本內的筆記不會被刪除，但會移至未分類。"
            );
            msg.AddButton("取消", ResponseType.Cancel);
            msg.AddButton("刪除筆記本", ResponseType.Accept);
            int resp = msg.Run();
            msg.Hide();
            msg.Dispose();

            if (resp == (int)ResponseType.Accept)
            {
                knownNotebooks.Remove(nbName);
                var notesToDelete = allNotes.Where(n => string.Equals(n.Notebook, nbName, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var note in notesToDelete)
                {
                    if (note.Tags.Contains("system:template"))
                    {
                        CloseOpenNoteWindow(note.Guid);
                        NoteStorage.DeleteNote(note);
                    }
                    else
                    {
                        note.SetNotebook(null);
                        note.LastMetadataChangeDate = DateTime.Now;
                        note.Save(NoteStorage.NoteDirectory);
                    }
                }
                if (string.Equals(currentNotebookFilter, nbName, StringComparison.OrdinalIgnoreCase))
                {
                    currentNotebookFilter = "All Notes";
                }
                foreach (var kvp in openNoteWindows)
                {
                    if (kvp.Value != null && kvp.Value.Handle != IntPtr.Zero)
                    {
                        kvp.Value.ReloadAvailableNotebooks(knownNotebooks, kvp.Value.NoteItem?.Notebook);
                    }
                }
                RefreshNotes();
            }
        }

        public static NoteItem GetOrCreateNotebookTemplate(string nbName)
        {
            var notes = NoteStorage.LoadAllNotes();
            var existingTmpl = notes.FirstOrDefault(n => n.Tags.Contains("system:template") && string.Equals(n.Notebook, nbName, StringComparison.OrdinalIgnoreCase));
            if (existingTmpl != null)
                return existingTmpl;

            bool isZh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
            string tmplTitle = isZh ? $"{nbName} 筆記本範本" : $"{nbName} Notebook Template";
            
            string uniqueTitle = tmplTitle;
            int counter = 1;
            while (notes.Any(n => string.Equals(n.Title, uniqueTitle, StringComparison.OrdinalIgnoreCase)))
            {
                uniqueTitle = $"{tmplTitle} ({counter++})";
            }

            string defaultBody = isZh ? "在此描述您的新筆記。" : "Describe your new note here.";
            string content = $"<note-content version=\"0.1\" xmlns=\"http://beatniksoftware.com/tomboy\" xmlns:link=\"http://beatniksoftware.com/tomboy/link\" xmlns:size=\"http://beatniksoftware.com/tomboy/size\" xml:space=\"preserve\"><note-title>{System.Security.SecurityElement.Escape(uniqueTitle)}</note-title>\n\n{defaultBody}</note-content>";

            var tmpl = new NoteItem
            {
                Title = uniqueTitle,
                XmlContent = content,
                Notebook = nbName,
                Tags = new List<string> { "system:template", $"system:notebook:{nbName}" },
                CreateDate = DateTime.Now,
                LastChangeDate = DateTime.Now,
                LastMetadataChangeDate = DateTime.Now
            };
            tmpl.Save(NoteStorage.NoteDirectory);
            return tmpl;
        }

        public static string GetNewNoteContent(string newTitle, string? nbName = null)
        {
            try
            {
                var notes = NoteStorage.LoadAllNotes();
                NoteItem? tmplNote = null;
                if (!string.IsNullOrWhiteSpace(nbName) && nbName != "All Notes" && nbName != "Unfiled Notes")
                {
                    tmplNote = notes.FirstOrDefault(n => n.Tags.Contains("system:template") && string.Equals(n.Notebook, nbName, StringComparison.OrdinalIgnoreCase));
                }
                if (tmplNote == null)
                {
                    tmplNote = notes.FirstOrDefault(n => (n.Tags.Contains("system:template") && string.IsNullOrEmpty(n.Notebook)) || n.Title == "New Note Template" || n.Title == "新增筆記範本");
                }

                if (tmplNote != null && !string.IsNullOrWhiteSpace(tmplNote.XmlContent))
                {
                    string safeOldTitle = System.Security.SecurityElement.Escape(tmplNote.Title);
                    string safeNewTitle = System.Security.SecurityElement.Escape(newTitle);

                    string content = tmplNote.XmlContent;
                    if (content.Contains($"<note-title>{safeOldTitle}</note-title>"))
                    {
                        content = content.Replace($"<note-title>{safeOldTitle}</note-title>", $"<note-title>{safeNewTitle}</note-title>");
                    }
                    else if (content.Contains($"<note-title>{tmplNote.Title}</note-title>"))
                    {
                        content = content.Replace($"<note-title>{tmplNote.Title}</note-title>", $"<note-title>{safeNewTitle}</note-title>");
                    }
                    else
                    {
                        content = content.Replace(safeOldTitle, safeNewTitle);
                    }
                    return content;
                }
            }
            catch { }

            return $"<note-content version=\"0.1\" xmlns=\"http://beatniksoftware.com/tomboy\" xmlns:link=\"http://beatniksoftware.com/tomboy/link\" xmlns:size=\"http://beatniksoftware.com/tomboy/size\" xml:space=\"preserve\"><note-title>{System.Security.SecurityElement.Escape(newTitle)}</note-title>\n\nDescribe your new note here.</note-content>";
        }

        public NoteItem CreateNewNote(string? title = null, string? nbName = null)
        {
            string noteTitle;
            if (!string.IsNullOrWhiteSpace(title))
            {
                noteTitle = title.Trim();
            }
            else
            {
                string baseTitle = $"New Note {DateTime.Now:yyyy-MM-dd HH:mm}";
                noteTitle = baseTitle;
                int suffix = 1;
                while (allNotes.Any(n => string.Equals(n.Title, noteTitle, StringComparison.OrdinalIgnoreCase)))
                {
                    noteTitle = $"{baseTitle} ({suffix++})";
                }
            }

            var newNote = new NoteItem
            {
                Title = noteTitle,
                XmlContent = GetNewNoteContent(noteTitle, nbName)
            };

            if (!string.IsNullOrWhiteSpace(nbName) && nbName != "All Notes" && nbName != "Unfiled Notes")
            {
                newNote.SetNotebook(nbName);
            }
            else
            {
                newNote.Notebook = string.Empty;
            }

            newNote.Save(NoteStorage.NoteDirectory);
            RefreshNotes();
            OpenNoteWindow(newNote, selectTitleOnOpen: true);
            return newNote;
        }

        private void CreateNewNoteInNotebook(string? nbName)
        {
            CreateNewNote(null, nbName);
        }

        private void OnNewNoteClicked(object? sender, EventArgs e)
        {
            CreateNewNote(null, null);
        }

        public static MainWindow? Instance { get; private set; }
        public static readonly Dictionary<string, NoteWindow> openNoteWindows = new();

        public static NoteWindow? GetOpenNoteWindow(string guid)
        {
            if (openNoteWindows.TryGetValue(guid, out var win) && win != null && win.Handle != IntPtr.Zero)
                return win;
            return null;
        }

        public static void RegisterOpenNoteWindow(string guid, NoteWindow win)
        {
            openNoteWindows[guid] = win;
        }

        private void OnDeleteClicked(object? sender, EventArgs e)
        {
            var selectedNotes = GetSelectedNotes();
            if (selectedNotes.Count == 0) return;

            bool isZh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
            string message;
            string details = isZh ? "刪除筆記後將永久無法復原。" : "If you delete notes they are permanently lost.";

            if (selectedNotes.Count == 1)
            {
                var note = selectedNotes[0];
                string safeTitle = GLib.Markup.EscapeText(note.Title);
                message = isZh ? $"確定要刪除筆記「{safeTitle}」嗎？" : $"Really delete note '{safeTitle}'?";
            }
            else
            {
                message = isZh ? $"確定要刪除這 {selectedNotes.Count} 篇選取的筆記嗎？" : $"Really delete these {selectedNotes.Count} notes?";
            }

            var msg = new MessageDialog(this, DialogFlags.Modal, MessageType.Question, ButtonsType.None, $"{message}\n{details}");
            msg.AddButton(isZh ? "取消" : "Cancel", ResponseType.Cancel);
            msg.AddButton(isZh ? "刪除" : "Delete", ResponseType.Accept);
            int response = msg.Run();
            msg.Hide();
            msg.Dispose();

            if (response == (int)ResponseType.Accept)
            {
                foreach (var note in selectedNotes)
                {
                    CloseOpenNoteWindow(note.Guid);
                    NoteStorage.DeleteNote(note);
                }
                RefreshNotes();
            }
        }

        private void OnNoteRowActivated(object o, RowActivatedArgs args)
        {
            if (notesListStore.GetIter(out TreeIter iter, args.Path))
            {
                var note = (NoteItem)notesListStore.GetValue(iter, 4);
                OpenNoteWindow(note, initialSearchText: SearchText);
            }
        }

        public void OpenNoteWindow(NoteItem note, bool selectTitleOnOpen = false, string? initialSearchText = null)
        {
            if (openNoteWindows.TryGetValue(note.Guid, out var existingWin) && existingWin != null && existingWin.Handle != IntPtr.Zero)
            {
                existingWin.Present();
                if (!string.IsNullOrWhiteSpace(initialSearchText))
                {
                    existingWin.OpenInNoteSearchBar(initialSearchText);
                }
                return;
            }

            var availableNbs = new List<string>();
            notebookStore.Foreach((model, path, iter) => {
                availableNbs.Add((string)model.GetValue(iter, 1));
                return false;
            });

            var win = new NoteWindow(note, availableNbs, (saved) => OnNoteSaved(saved), selectTitleOnOpen: selectTitleOnOpen, initialSearchText: initialSearchText);
            openNoteWindows[note.Guid] = win;
            win.DeleteEvent += (s, e) => {
                openNoteWindows.Remove(note.Guid);
            };
            win.Destroyed += (s, e) => {
                openNoteWindows.Remove(note.Guid);
            };
            win.ShowAll();
            win.Present();
        }

        public static void OpenNote(NoteItem note, bool selectTitleOnOpen = false, string? initialSearchText = null)
        {
            if (openNoteWindows.TryGetValue(note.Guid, out var existingWin) && existingWin != null && existingWin.Handle != IntPtr.Zero)
            {
                existingWin.Present();
                if (!string.IsNullOrWhiteSpace(initialSearchText))
                {
                    existingWin.OpenInNoteSearchBar(initialSearchText);
                }
                return;
            }

            if (Instance != null && Instance.Handle != IntPtr.Zero)
            {
                Instance.OpenNoteWindow(note, selectTitleOnOpen, initialSearchText);
                return;
            }

            var allNotes = NoteStorage.LoadAllNotes();
            var availableNbs = allNotes.Select(n => n.Notebook).Where(b => !string.IsNullOrEmpty(b)).Distinct();
            var win = new NoteWindow(note, availableNbs, onSave: (saved) => Instance?.OnNoteSaved(saved), selectTitleOnOpen: selectTitleOnOpen, initialSearchText: initialSearchText);
            openNoteWindows[note.Guid] = win;
            win.DeleteEvent += (s, e) => openNoteWindows.Remove(note.Guid);
            win.Destroyed += (s, e) => openNoteWindows.Remove(note.Guid);
            win.ShowAll();
            win.Present();
        }

        public bool OpenNoteByUriOrTitle(string uriOrTitleOrPath)
        {
            if (string.IsNullOrWhiteSpace(uriOrTitleOrPath)) return false;

            string target = uriOrTitleOrPath.Trim();
            if (target.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var fileUri = new Uri(target);
                    target = fileUri.LocalPath;
                }
                catch
                {
                    target = target.Substring("file://".Length);
                }
            }

            if (target.StartsWith("note://tomboy/", StringComparison.OrdinalIgnoreCase))
            {
                target = target.Substring("note://tomboy/".Length).Trim();
            }

            // 1. Check if it is an existing file path (e.g. ~/.local/share/tomboy/<guid>.note)
            if (File.Exists(target))
            {
                string guidCandidate = System.IO.Path.GetFileNameWithoutExtension(target);
                var existing = allNotes.FirstOrDefault(n => 
                    string.Equals(n.FilePath, target, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n.Guid, guidCandidate, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    OpenNoteWindow(existing);
                    return true;
                }

                try
                {
                    var loadedNote = NoteItem.LoadFromFile(target);
                    if (loadedNote != null)
                    {
                        allNotes.Add(loadedNote);
                        RefreshNotes();
                        OpenNoteWindow(loadedNote);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error loading note file {target}: {ex.Message}");
                }
            }

            // 2. Check by GUID
            var note = allNotes.FirstOrDefault(n => string.Equals(n.Guid, target, StringComparison.OrdinalIgnoreCase));

            // 3. Check by Title
            if (note == null)
            {
                note = allNotes.FirstOrDefault(n => string.Equals(n.Title, target, StringComparison.OrdinalIgnoreCase));
            }

            // 4. Check by File name without extension (if target was a guid with .note or similar)
            if (note == null)
            {
                string guidPart = System.IO.Path.GetFileNameWithoutExtension(target);
                note = allNotes.FirstOrDefault(n => string.Equals(n.Guid, guidPart, StringComparison.OrdinalIgnoreCase));
            }

            // 5. If still not found, try reloading notes in case it was created externally
            if (note == null)
            {
                allNotes = NoteStorage.LoadAllNotes();
                note = allNotes.FirstOrDefault(n => 
                    string.Equals(n.Guid, target, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n.Title, target, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(System.IO.Path.GetFileNameWithoutExtension(n.FilePath), target, StringComparison.OrdinalIgnoreCase));
            }

            if (note != null)
            {
                OpenNoteWindow(note);
                return true;
            }

            return false;
        }

        public static void UnregisterOpenNoteWindow(string guid)
        {
            openNoteWindows.Remove(guid);
        }

        public static void CloseOpenNoteWindow(string guid)
        {
            if (openNoteWindows.TryGetValue(guid, out var win) && win != null && win.Handle != IntPtr.Zero)
            {
                openNoteWindows.Remove(guid);
                win.CloseWithoutSaving();
            }
        }

        public static void ReloadOpenNoteWindow(NoteItem updatedNote)
        {
            if (openNoteWindows.TryGetValue(updatedNote.Guid, out var win) && win != null && win.Handle != IntPtr.Zero)
            {
                win.ReloadNote(updatedNote);
            }
        }

        public void OpenStartHereNote()
        {
            var startHere = allNotes.FirstOrDefault(n => n.Title == "Start Here" || n.Title == "從這裡開始");
            if (startHere == null)
            {
                startHere = NoteStorage.CreateDefaultStartHereNote();
                startHere.Save(NoteStorage.NoteDirectory);
                RefreshNotes();
            }
            OpenNoteWindow(startHere);
        }

        public void OnSyncAction()
        {
            var cfg = Preferences.Current;
            if (!string.IsNullOrWhiteSpace(cfg.SyncSelectedServiceAddin))
            {
                statusBar.Push(0, "正在同步筆記...");
                var res = SyncService.SynchronizeConfigured();
                statusBar.Push(0, res.Message);
                RefreshNotes();
                var dlg = new MessageDialog(this, DialogFlags.Modal, res.Success ? MessageType.Info : MessageType.Warning, ButtonsType.Ok, GLib.Markup.EscapeText(res.Message));
                dlg.Run();
                dlg.Hide();
                dlg.Dispose();
            }
            else
            {
                new SyncWindow(() => RefreshNotes()).ShowAll();
            }
        }

        private List<NoteItem> GetSelectedNotes()
        {
            var result = new List<NoteItem>();
            var paths = notesTreeView.Selection.GetSelectedRows();
            if (paths != null)
            {
                foreach (var path in paths)
                {
                    if (notesListStore.GetIter(out TreeIter iter, path))
                    {
                        var note = (NoteItem)notesListStore.GetValue(iter, 4);
                        if (note != null)
                        {
                            result.Add(note);
                        }
                    }
                }
            }
            return result;
        }

        [GLib.ConnectBefore]
        private void OnNotesTreeButtonPress(object o, ButtonPressEventArgs args)
        {
            if (args.Event.Window != notesTreeView.BinWindow)
            {
                return;
            }

            if (!notesTreeView.GetPathAtPos((int)args.Event.X, (int)args.Event.Y, out TreePath path, out _, out _, out _))
            {
                return;
            }

            clickX = (int)args.Event.X;
            clickY = (int)args.Event.Y;

            if (args.Event.Type == EventType.TwoButtonPress)
            {
                if (args.Event.Button == 1 && (args.Event.State & (ModifierType.ControlMask | ModifierType.ShiftMask)) == 0)
                {
                    notesTreeView.Selection.UnselectAll();
                    notesTreeView.Selection.SelectPath(path);
                    if (notesListStore.GetIter(out TreeIter iter, path))
                    {
                        var note = (NoteItem)notesListStore.GetValue(iter, 4);
                        if (note != null) OpenNoteWindow(note, initialSearchText: SearchText);
                    }
                    args.RetVal = true;
                    return;
                }
            }
            else if (args.Event.Type == EventType.ButtonPress)
            {
                if (args.Event.Button == 3) // Right-click context menu
                {
                    if (!notesTreeView.Selection.PathIsSelected(path))
                    {
                        notesTreeView.Selection.UnselectAll();
                        notesTreeView.Selection.SelectPath(path);
                    }

                    ShowNotesContextMenu();
                    args.RetVal = true;
                    return;
                }
                else if (args.Event.Button == 1)
                {
                    // If clicking on an already selected row without Ctrl/Shift,
                    // do not collapse the selection immediately so the user can drag multiple notes!
                    if (notesTreeView.Selection.PathIsSelected(path) &&
                        (args.Event.State & (ModifierType.ControlMask | ModifierType.ShiftMask)) == 0)
                    {
                        args.RetVal = true;
                        return;
                    }
                }
            }
        }

        [GLib.ConnectBefore]
        private void OnNotesTreeMotionNotify(object o, MotionNotifyEventArgs args)
        {
            if ((args.Event.State & ModifierType.Button1Mask) == 0)
            {
                return;
            }
            if (args.Event.Window != notesTreeView.BinWindow)
            {
                return;
            }

            if (!Gtk.Drag.CheckThreshold(notesTreeView, clickX, clickY, (int)args.Event.X, (int)args.Event.Y))
            {
                return;
            }

            if (!notesTreeView.GetPathAtPos((int)args.Event.X, (int)args.Event.Y, out TreePath path))
            {
                return;
            }

            args.RetVal = true;
            Gtk.Drag.Begin(notesTreeView, new TargetList(dragTargets), DragAction.Move, 1, args.Event);
        }

        private void OnNotesTreeButtonRelease(object o, ButtonReleaseEventArgs args)
        {
            if (!Gtk.Drag.CheckThreshold(notesTreeView, clickX, clickY, (int)args.Event.X, (int)args.Event.Y) &&
                (args.Event.State & (ModifierType.ControlMask | ModifierType.ShiftMask)) == 0 &&
                notesTreeView.Selection.CountSelectedRows() > 1)
            {
                if (notesTreeView.GetPathAtPos((int)args.Event.X, (int)args.Event.Y, out TreePath path))
                {
                    notesTreeView.Selection.UnselectAll();
                    notesTreeView.Selection.SelectPath(path);
                }
            }
        }

        private void ShowNotesContextMenu()
        {
            var selectedNotes = GetSelectedNotes();
            if (selectedNotes.Count == 0) return;

            var menu = new Menu();

            if (selectedNotes.Count == 1)
            {
                var note = selectedNotes[0];
                var openItem = new MenuItem("📖 開啟筆記(_O)");
                openItem.Activated += (s, e) => OpenNoteWindow(note, initialSearchText: SearchText);
                menu.Append(openItem);

                var exportItem = new MenuItem("🌐 輸出成 HTML(_E)...");
                exportItem.Activated += (s, e) => HtmlExportService.PromptExportNote(note, this);
                menu.Append(exportItem);

                menu.Append(new SeparatorMenuItem());

                var deleteItem = new MenuItem("🗑️ 刪除筆記(_D)");
                deleteItem.Activated += OnDeleteClicked;
                menu.Append(deleteItem);
            }
            else
            {
                var openItem = new MenuItem($"📖 開啟選取的 {selectedNotes.Count} 篇筆記(_O)");
                openItem.Activated += (s, e) => {
                    foreach (var note in selectedNotes)
                    {
                        OpenNoteWindow(note, initialSearchText: SearchText);
                    }
                };
                menu.Append(openItem);

                var exportItem = new MenuItem($"🌐 輸出選取的 {selectedNotes.Count} 篇筆記為 HTML(_E)...");
                exportItem.Activated += (s, e) => {
                    HtmlExportService.PromptExportAllNotes(selectedNotes, this, "選取的筆記");
                };
                menu.Append(exportItem);

                menu.Append(new SeparatorMenuItem());

                var deleteItem = new MenuItem($"🗑️ 刪除選取的 {selectedNotes.Count} 篇筆記(_D)");
                deleteItem.Activated += OnDeleteClicked;
                menu.Append(deleteItem);
            }

            menu.ShowAll();
            menu.Popup();
        }

        private void OnExportSelectedNoteToHtml(object? sender, EventArgs e)
        {
            var selectedNotes = GetSelectedNotes();
            if (selectedNotes.Count == 1)
            {
                HtmlExportService.PromptExportNote(selectedNotes[0], this);
            }
            else if (selectedNotes.Count > 1)
            {
                HtmlExportService.PromptExportAllNotes(selectedNotes, this, "選取的筆記");
            }
            else
            {
                var emptyDlg = new MessageDialog(this, DialogFlags.Modal, MessageType.Info, ButtonsType.Ok, "請先選取要匯出的筆記。");
                emptyDlg.Run();
                emptyDlg.Hide();
                emptyDlg.Dispose();
            }
        }

        private List<NoteItem> GetCurrentFilteredNotes()
        {
            var list = new List<NoteItem>();
            notesListStore.Foreach((model, path, iter) => {
                var note = (NoteItem)model.GetValue(iter, 4);
                if (note != null) list.Add(note);
                return false;
            });
            return list;
        }

        private void OnNotesTreeDragDataGet(object o, DragDataGetArgs args)
        {
            var selectedNotes = GetSelectedNotes();
            if (selectedNotes.Count == 0) return;

            var sb = new System.Text.StringBuilder();
            foreach (var note in selectedNotes)
            {
                sb.Append($"note://tomboy/{note.Guid}\r\n");
            }

            string uriData = sb.ToString();
            args.SelectionData.Set(
                Gdk.Atom.Intern("text/uri-list", false),
                8,
                System.Text.Encoding.UTF8.GetBytes(uriData)
            );
            args.SelectionData.Text = string.Join("\n", selectedNotes.Select(n => n.Guid));
        }

        private void OnNotebookTreeDragMotion(object o, DragMotionArgs args)
        {
            if (notebookTreeView.GetDestRowAtPos(args.X, args.Y, out TreePath path, out TreeViewDropPosition pos))
            {
                if (notebookStore.GetIter(out TreeIter iter, path))
                {
                    string nbName = (string)notebookStore.GetValue(iter, 1);
                    if (nbName == "All Notes")
                    {
                        notebookTreeView.SetDragDestRow(null, TreeViewDropPosition.IntoOrAfter);
                        Gdk.Drag.Status(args.Context, 0, args.Time);
                        args.RetVal = false;
                        return;
                    }

                    notebookTreeView.SetDragDestRow(path, TreeViewDropPosition.IntoOrAfter);
                    Gdk.Drag.Status(args.Context, Gdk.DragAction.Move, args.Time);
                    args.RetVal = true;
                    return;
                }
            }

            notebookTreeView.SetDragDestRow(null, TreeViewDropPosition.IntoOrAfter);
            Gdk.Drag.Status(args.Context, 0, args.Time);
            args.RetVal = false;
        }

        private void OnNotebookTreeDragLeave(object o, DragLeaveArgs args)
        {
            notebookTreeView.SetDragDestRow(null, TreeViewDropPosition.IntoOrAfter);
        }

        private void OnNotebookTreeDragDataReceived(object o, DragDataReceivedArgs args)
        {
            notebookTreeView.SetDragDestRow(null, TreeViewDropPosition.IntoOrAfter);

            if (notebookTreeView.GetDestRowAtPos(args.X, args.Y, out TreePath path, out TreeViewDropPosition pos))
            {
                if (notebookStore.GetIter(out TreeIter iter, path))
                {
                    string destNb = (string)notebookStore.GetValue(iter, 1);
                    if (destNb == "All Notes")
                    {
                        Gtk.Drag.Finish(args.Context, false, false, args.Time);
                        return;
                    }

                    string raw = string.Empty;
                    if (args.SelectionData.Data != null && args.SelectionData.Data.Length > 0)
                    {
                        raw = System.Text.Encoding.UTF8.GetString(args.SelectionData.Data);
                    }
                    if (string.IsNullOrEmpty(raw) && !string.IsNullOrEmpty(args.SelectionData.Text))
                    {
                        raw = args.SelectionData.Text;
                    }

                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        bool anyMoved = false;

                        foreach (var line in lines)
                        {
                            string item = line.Trim();
                            if (item.StartsWith("note://tomboy/"))
                            {
                                item = item.Substring("note://tomboy/".Length).Trim();
                            }

                            var note = allNotes.FirstOrDefault(n => n.Guid == item || n.Title == item);
                            if (note != null)
                            {
                                string? targetNb = (destNb == "Unfiled Notes") ? null : destNb;
                                string currentNb = note.Notebook ?? string.Empty;
                                string nextNb = targetNb ?? string.Empty;

                                if (currentNb != nextNb)
                                {
                                    note.SetNotebook(targetNb);
                                    note.Save(NoteStorage.NoteDirectory);
                                    anyMoved = true;

                                    if (openNoteWindows.TryGetValue(note.Guid, out var openWin) && openWin != null && openWin.Handle != IntPtr.Zero)
                                    {
                                        openWin.UpdateNotebookDisplay(targetNb);
                                    }
                                }
                            }
                        }

                        if (anyMoved)
                        {
                            RefreshNotes();
                            Gtk.Drag.Finish(args.Context, true, false, args.Time);
                            return;
                        }
                    }
                }
            }

            Gtk.Drag.Finish(args.Context, false, false, args.Time);
        }
    }
}
