using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Oculus.Interaction;
using Oculus.Interaction.HandGrab;
using TMPro;
using UnityEngine;

/// <summary>
/// "Build It Yourself" mode: a panel holding exactly one set's parts, in their colors and quantities.
/// Filter by category, page through, and grab a part straight out of the bin (its count goes down).
/// Dropping one of the set's parts in the trash puts it back in the bin. "Finish Model" bonds what
/// you've built into one model, and "Separate" breaks that bond again. Only the parts on screen exist
/// as real bricks, so big sets stay light.
/// </summary>
public class PartsBin : MonoBehaviour
{
    const int CategoriesPerPage = 9;
    const float CategoryWidth = 0.085f, ButtonHeight = 0.022f, Gap = 0.005f;
    const float Margin = 0.01f, HeaderHeight = 0.026f, PagingHeight = 0.028f;
    const float ToggleRowHeight = 0.044f;
    const float HandFocusRadius = 0.085f;
    const float FinishConfirmSeconds = 3f;
    const float FooterHeight = 0.04f;
    const float FooterButtonWidth = 0.10f;
    const float InstructionsWidth = 0.075f;
    const float TitleEndMargin = 0.033f;
    const string AllCategory = "All";
    const string PreviewToggleKey = "PartPreviewScale";
    const string PanelToggleKey = "PartPanelSize";

    static readonly string[] CategoryOrder = { "Brick", "Plate", "Tile", "Slope" };

    class Entry
    {
        public BrickPartData part;
        public int colorCode;
        public int total;
        public int remaining;
    }

    Sandbox _sandbox;
    MenuPanel _panel;

    SetData _set;
    readonly List<Entry> _entries = new List<Entry>();
    // The filters down the left, each switched on or off and shown as its own column when on: part types
    // ("Brick", ...) and colors ("c<code>"). Both on = parts of that type in that color; neither = everything.
    class Filter
    {
        public string name;          // on its toggle button
        public string allLabel;      // its "everything" row
        public string prefsKey;
        public System.Func<Entry, string> groupOf;
        public readonly List<string> groups = new List<string>(); // fixed order, without "All"
        public bool on;
        public string selected = AllCategory;
        public int page;

        public bool Passes(Entry entry) => !on || selected == AllCategory || groupOf(entry) == selected;

        public void Reset()
        {
            selected = AllCategory;
            page = 0;
        }
    }

    readonly Filter _type = new Filter
    {
        name = "Type", allLabel = "All Types", prefsKey = "BinFilterType", groupOf = e => e.part.Category,
        on = PlayerPrefs.GetInt("BinFilterType", 1) == 1,
    };
    readonly Filter _color = new Filter
    {
        name = "Color", allLabel = "All Colors", prefsKey = "BinFilterColor", groupOf = e => ColorGroup(e.colorCode),
        on = PlayerPrefs.GetInt("BinFilterColor", 0) == 1,
    };
    Filter[] Filters => new[] { _type, _color };

    int _page;
    float _cellSize;
    bool _rebuildPending;
    float _finishArmedUntil;
    MenuButton _finishPanelButton;
    MenuButton _finishLabelButton; // the button whose label last matched _finishLabelArmed
    bool _finishLabelArmed;

    readonly List<PartPreviewSlot> _slots = new List<PartPreviewSlot>();
    readonly Dictionary<Brick, PartPreviewSlot> _brickSlots = new Dictionary<Brick, PartPreviewSlot>();
    readonly List<Brick> _built = new List<Brick>();
    PartPreviewSlot _focused;

    // A grip grab from the bin takes the whole stack: the brick in hand stands for itself plus these extras.
    class HeldStack
    {
        public Entry entry;
        public int extra;
        public TextMeshPro label;
    }
    readonly Dictionary<Brick, HeldStack> _heldStacks = new Dictionary<Brick, HeldStack>();
    readonly Dictionary<Brick, (Entry entry, int extra)> _pendingStacks =
        new Dictionary<Brick, (Entry, int)>();

    /// <summary>True while a set is being built from its parts (even if the panel is hidden).</summary>
    public bool IsActive => _set != null;
    public string SetTitle => _set != null ? _set.title : "";
    public SetData Set => _set;

    /// <summary>Whether this brick was taken out of the bin (so a save can tell set parts from extras).</summary>
    public bool IsFromBin(Brick brick) => _set != null && _built.Contains(brick);

    public void Init(Sandbox sandbox)
    {
        _sandbox = sandbox;
        _panel = MenuPanel.Create("Parts Bin", "", new Vector2(0.3f, 0.3f), sandbox.CreateHandle());
        _panel.Close();
        Brick.PreviewTaken += OnPreviewTaken;
        Brick.Trashed += OnTrashed;
        WristInventory.Stored += OnStored;
        UndoHistory.Restored += OnRestored;
    }

    void OnDestroy()
    {
        Brick.PreviewTaken -= OnPreviewTaken;
        Brick.Trashed -= OnTrashed;
        WristInventory.Stored -= OnStored;
        UndoHistory.Restored -= OnRestored;
    }

    void UpdateFocus()
    {
        PartPreviewSlot focus = null;
        foreach (PartPreviewSlot slot in _slots)
        {
            if (slot != null && slot.RayHover)
            {
                focus = slot;
                break;
            }
        }

        PartPreviewSlot handFocus = null;
        if (focus == null)
        {
            float nearest = HandFocusRadius;
            for (int hand = 0; hand < 2; hand++)
            {
                Transform anchor = WristInventory.HandTransform(hand);
                if (anchor == null)
                    continue;
                foreach (PartPreviewSlot slot in _slots)
                {
                    if (slot == null)
                        continue;
                    float distance = Vector3.Distance(anchor.position, slot.transform.position);
                    if (distance >= nearest)
                        continue;
                    nearest = distance;
                    handFocus = slot;
                }
            }
        }

        foreach (PartPreviewSlot slot in _slots)
        {
            if (slot != null)
                slot.SetHandFocus(slot == handFocus);
        }
        if (focus == null)
            focus = handFocus;

        _focused = focus;
    }

    // Undo brought a trashed set part back: it leaves the bin again.
    void OnRestored(Brick brick)
    {
        if (_set == null || brick == null)
            return;
        if (brick.IsLockedBody)
        {
            TakePiecesExact(brick.Locked.pieces.Where(p => p.fromSet).Select(p => (p.part, p.colorCode)));
            return;
        }
        Entry entry = _entries.Find(e => e.part == brick.part && e.colorCode == brick.colorCode);
        if (entry == null || entry.remaining == 0)
            return;
        entry.remaining--;
        _built.Add(brick);
        RequestRebuild();
    }

    // ---------- Starting, showing, finishing ----------

    public void Begin(SetData set)
    {
        End();
        _set = set;

        int missing = 0;
        foreach (SetData.InventoryItem item in set.PartsList())
        {
            BrickPartData part = _sandbox.FindPart(item.partId);
            if (part == null)
            {
                missing += item.quantity;
                continue;
            }
            _entries.Add(new Entry { part = part, colorCode = item.colorCode, total = item.quantity, remaining = item.quantity });
        }

        // Sorted like a parts list: by type, then part, then color.
        _entries.Sort((a, b) =>
        {
            int byCategory = CategoryRank(a.part.Category).CompareTo(CategoryRank(b.part.Category));
            if (byCategory != 0)
                return byCategory;
            int byName = string.CompareOrdinal(a.part.description, b.part.description);
            return byName != 0 ? byName : a.colorCode.CompareTo(b.colorCode);
        });

        _type.groups.AddRange(_entries.Select(e => e.part.Category).Distinct());
        // Colors with the most parts first.
        _color.groups.AddRange(_entries.GroupBy(e => e.colorCode).OrderByDescending(g => g.Sum(e => e.total))
                                       .Select(g => ColorGroup(g.Key)));
        foreach (Filter filter in Filters)
            filter.Reset();
        _page = 0;

        Show();
        if (missing > 0)
            Sandbox.Message($"{missing} parts aren't available and were left out");
    }

    /// <summary>
    /// Picks a saved build back up: the set's bin again, minus the parts already in the loaded model
    /// (and on the wrists), which count as taken out of it.
    /// </summary>
    public void Resume(SetData set, IEnumerable<Brick> alreadyTaken)
    {
        Begin(set);
        foreach (Brick brick in alreadyTaken)
        {
            if (TakeFromBin(brick.part, brick.colorCode))
                _built.Add(brick);
        }
        if (_panel.IsOpen)
            Rebuild();
    }

    // Set parts that are ready-made assemblies are built as their separate pieces (see Sandbox.SplitAssembly):
    // how many of each assembly's pieces have been counted, so every full set of them takes one from the bin.
    readonly Dictionary<Entry, int> _assemblyPieces = new Dictionary<Entry, int>();

    // Counts a part as taken out of the bin. False if it isn't one of the set's parts (or none are left).
    bool TakeFromBin(BrickPartData part, int colorCode)
    {
        if (part == null)
            return false;
        Entry entry = _entries.Find(e => e.part == part && e.colorCode == colorCode && e.remaining > 0);
        if (entry != null)
        {
            entry.remaining--;
            return true;
        }

        entry = _entries.Find(e => e.colorCode == colorCode && e.part.IsAssembly && e.part.components.Any(c => c.partId == part.partId));
        if (entry == null)
            return false;
        _assemblyPieces.TryGetValue(entry, out int seen);
        _assemblyPieces[entry] = seen + 1;
        if (seen % entry.part.components.Length == 0 && entry.remaining > 0)
            entry.remaining--;
        return true;
    }

    /// <summary>A brick that came from the bin has been collapsed into a locked body (its piece remembers that).</summary>
    public void Forget(Brick brick) => _built.Remove(brick);

    /// <summary>A brick made from a locked piece that originally came out of the bin.</summary>
    public void Adopt(Brick brick)
    {
        if (_set != null && !_built.Contains(brick))
            _built.Add(brick);
    }

    /// <summary>
    /// Counts pieces of loaded locked bodies as already taken out of the bin. All at once, with one redraw:
    /// redrawing after each piece made loading a finished 1,210-piece car take 88 s plus a 17 s freeze.
    /// </summary>
    public void TakePieces(IEnumerable<(BrickPartData part, int colorCode)> pieces)
    {
        bool any = false;
        foreach ((BrickPartData part, int colorCode) in pieces)
            any |= TakeFromBin(part, colorCode);
        if (any && _panel.IsOpen)
            Rebuild();
    }

    /// <summary>Puts a locked body's pieces back in the bin. Exact entries only, like <see cref="TakePiecesExact"/>.</summary>
    public void ReturnPieces(IEnumerable<(BrickPartData part, int colorCode)> pieces)
    {
        bool any = false;
        foreach ((BrickPartData part, int colorCode) in pieces)
        {
            Entry entry = _entries.Find(e => e.part == part && e.colorCode == colorCode);
            if (entry == null || entry.remaining >= entry.total)
                continue;
            entry.remaining++;
            any = true;
        }
        if (any && _panel.IsOpen)
            Rebuild();
    }

    /// <summary>
    /// The inverse of <see cref="ReturnPieces"/>: exact bin entries only, not ready-made assembly components.
    /// The assembly-aware <see cref="TakePieces"/> would consume a component that ReturnPieces cannot put back.
    /// </summary>
    public void TakePiecesExact(IEnumerable<(BrickPartData part, int colorCode)> pieces)
    {
        bool any = false;
        foreach ((BrickPartData part, int colorCode) in pieces)
        {
            Entry entry = _entries.Find(e => e.part == part && e.colorCode == colorCode && e.remaining > 0);
            if (entry == null)
                continue;
            entry.remaining--;
            any = true;
        }
        if (any && _panel.IsOpen)
            Rebuild();
    }

    public void Show()
    {
        if (_set == null)
            return;
        (Vector3 position, Quaternion rotation) = _sandbox.InFrontOfUser(0.12f, 0.05f);
        if (!_panel.IsOpen)
            _panel.Open(position, rotation);
        Rebuild();
    }

    public void Hide() => _panel.Close();

    /// <summary>Ends the session. Bricks you've built stay where they are.</summary>
    public void End()
    {
        foreach (Brick brick in _heldStacks.Keys.ToList())
            RemoveStack(brick);
        ClearPreviews();
        _panel.Close();
        _entries.Clear();
        foreach (Filter filter in Filters)
            filter.groups.Clear();
        _built.Clear();
        _assemblyPieces.Clear();
        _pendingStacks.Clear();
        _finishArmedUntil = 0f;
        _finishPanelButton = null;
        _finishLabelButton = null;
        _set = null;
    }

    /// <summary>Whether Finish Model has been armed and is waiting for its second click.</summary>
    public bool FinishArmed => Time.time < _finishArmedUntil;

    /// <summary>
    /// First click arms Finish Model; a second click within 3 seconds goes ahead. Returns true when the
    /// caller should call <see cref="FinishModel"/>.
    /// </summary>
    public bool ConfirmFinish()
    {
        if (_set == null)
            return false;
        if (FinishArmed)
        {
            _finishArmedUntil = 0f;
            return true;
        }
        if (BuiltModel().Count == 0)
        {
            Sandbox.Message("Nothing built yet");
            return false;
        }
        _finishArmedUntil = Time.time + FinishConfirmSeconds;
        return false;
    }

    /// <summary>Bonds everything built from this set into one model.</summary>
    public void FinishModel()
    {
        _finishArmedUntil = 0f;
        List<Brick> model = BuiltModel();
        if (model.Count == 0)
        {
            Sandbox.Message("Nothing built yet");
            return;
        }

        // Already one bond: don't leave a no-op step in Undo.
        Brick.Bond bond = model[0].CurrentBond;
        if (bond != null && model.All(b => b.CurrentBond == bond))
        {
            Sandbox.Message($"{_set.title}: already one model");
            return;
        }

        UndoHistory.RecordUnbond(model, "finishing the model");
        Brick.BondTogether(model);
        Sandbox.Message($"{_set.title}: {model.Count} parts bonded into one model");
    }

    /// <summary>Breaks the bond Finish Model made, so every built part can be moved on its own again.</summary>
    public void SeparateModel()
    {
        _finishArmedUntil = 0f; // a separate click cancels a pending finish
        List<Brick> model = BuiltModel();
        int separated = model.Count(b => b.CurrentBond != null);
        if (separated == 0)
        {
            Sandbox.Message(model.Count == 0 ? "Nothing built yet" : "Model is already separate");
            return;
        }
        UndoHistory.RecordMove(model, "separating the model");
        foreach (Brick brick in model)
            brick.LeaveBond();
        Sandbox.Message($"{_set.title}: {separated} parts separated");
    }

    List<Brick> BuiltModel() =>
        _built.Where(b => b != null && b.isActiveAndEnabled && !b.IsStored && !b.IsPreview).ToList();

    void OnFinishClicked()
    {
        if (ConfirmFinish())
            FinishModel();
        RefreshFinishButton();
    }

    // The header button's own label; the start menu has a separate one in Sandbox. Only writes on a change,
    // so it doesn't fight MarqueeText while the button is pointed at.
    void RefreshFinishButton()
    {
        if (_finishPanelButton == null || _finishPanelButton.Label == null)
            return;
        bool armed = FinishArmed;
        if (_finishPanelButton == _finishLabelButton && armed == _finishLabelArmed)
            return;
        _finishLabelButton = _finishPanelButton;
        _finishLabelArmed = armed;
        _finishPanelButton.Label.text = armed ? "Click again" : "Finish Model";
    }

    // ---------- Panel ----------

    /// <summary>
    /// Marks the panel for one rebuild after a batch of changes. A whole group trashed or restored at once
    /// can otherwise rebuild the bin once per brick.
    /// </summary>
    void RequestRebuild()
    {
        if (_panel != null && _panel.IsOpen)
            _rebuildPending = true;
    }

    void Rebuild()
    {
        ClearPreviews();
        _panel.ClearContent();
        _panel.SetTitle(_set.title);

        // Used-up parts (and groups with nothing left) drop out, so what's left is easy to find.
        List<Filter> filterColumns = Filters.Where(f => f.on).ToList();
        var columnGroups = new List<List<string>>();
        foreach (Filter filter in filterColumns)
        {
            List<string> groups = VisibleGroups(filter);
            if (!groups.Contains(filter.selected))
            {
                filter.Reset();
                _page = 0;
                groups = VisibleGroups(filter);
            }
            columnGroups.Add(groups);
        }
        // A column's choice can leave the other one's (picked earlier) with nothing: check again.
        for (int c = 0; c < filterColumns.Count; c++)
        {
            columnGroups[c] = VisibleGroups(filterColumns[c]);
            if (!columnGroups[c].Contains(filterColumns[c].selected))
            {
                filterColumns[c].Reset();
                _page = 0;
            }
        }
        List<Entry> shown = _entries.Where(e => e.remaining > 0 && Filters.All(f => f.Passes(e))).ToList();
        int columns = PartPickerSettings.Columns;
        int rows = PartPickerSettings.Rows;
        float filtersWidth = filterColumns.Count == 0 ? CategoryWidth : filterColumns.Count * CategoryWidth + (filterColumns.Count - 1) * Gap;
        int columnRows = columnGroups.Count == 0 ? 0
            : columnGroups.Max(g => Mathf.Min(g.Count, CategoriesPerPage) + (g.Count > CategoriesPerPage ? 1 : 0));
        float categoryHeight = (1 + columnRows) * (ButtonHeight + Gap);

        float availableWidth = PartPickerSettings.BaseWidth - Margin * 3f;
        float availableHeight = PartPickerSettings.BaseHeight - 0.04f - Margin - ToggleRowHeight - HeaderHeight - PagingHeight;
        _cellSize = PartGridLayout.CellSize(availableWidth, availableHeight, columns, rows);

        List<PartGridLayout.Page<Entry>> pages = PartGridLayout.Paginate(shown,
            e => PartGridLayout.Footprint(e.part), PartPickerSettings.PreviewScale,
            _cellSize, columns, rows);
        int pageCount = Mathf.Max(1, pages.Count);
        _page = Mathf.Clamp(_page, 0, pageCount - 1);
        PartGridLayout.Page<Entry> page = pages.Count > 0 ? pages[_page] : null;

        float gridWidth = columns * _cellSize;
        float gridHeight = HeaderHeight + rows * (_cellSize + PartPickerSettings.LabelBandHeight) + PagingHeight;
        var size = new Vector2(PartPickerSettings.BaseWidth + filtersWidth,
                               0.04f + ToggleRowHeight + Mathf.Max(gridHeight, categoryHeight) + Margin + FooterHeight);
        size.y = Mathf.Max(size.y, PartPickerSettings.BaseHeight + FooterHeight);
        _panel.SetSize(size);

        float left = -size.x * 0.5f + Margin;
        float top = _panel.ContentTop;
        float toggleY = top - 0.033f;
        float headingY = top - 0.008f;
        float headerTop = top - ToggleRowHeight;
        float gridLeft = left + filtersWidth + Margin;

        // Instructions follows the centred set name, so short names keep it close and long ones get room.
        float titleRight = _panel.LayoutTitleCentered(InstructionsWidth + Gap + TitleEndMargin);
        float bookX = Mathf.Min(titleRight + Gap + InstructionsWidth * 0.5f,
                                size.x * 0.5f - TitleEndMargin - InstructionsWidth * 0.5f);
        MenuButton book = MenuButton.Create(_panel.Content, "Instructions",
            new Vector3(bookX, _panel.TitleRowY, 0f), new Vector2(InstructionsWidth, 0.02f),
            MenuStyle.Button, "Instructions");
        book.Clicked += () => _sandbox.OpenBook(_set);

        // Preview scale and panel size, saved between sessions.
        float tx = gridLeft;
        float previewStart = tx;
        AddToggle("80%", !PartPickerSettings.SmallerPreviews, 0.042f, ref tx, toggleY,
                  () => { PartPickerSettings.SetPreviewScale(false); Rebuild(); });
        AddToggle("60%", PartPickerSettings.SmallerPreviews, 0.042f, ref tx, toggleY,
                  () => { PartPickerSettings.SetPreviewScale(true); Rebuild(); });
        float previewEnd = tx;
        tx += 0.008f;
        float panelStart = tx;
        AddToggle("Standard", !PartPickerSettings.LargePanel, 0.062f, ref tx, toggleY,
                  () => { PartPickerSettings.SetPanelSize(false); Rebuild(); });
        AddToggle("Large", PartPickerSettings.LargePanel, 0.062f, ref tx, toggleY,
                  () => { PartPickerSettings.SetPanelSize(true); Rebuild(); });
        float panelEnd = tx;
        AddHeading("Preview Size", previewStart, previewEnd, headingY);
        AddHeading("Panel Size", panelStart, panelEnd, headingY);

        BuildFilterToggles(left, filtersWidth, headerTop - ButtonHeight * 0.5f);
        for (int c = 0; c < filterColumns.Count; c++)
        {
            BuildFilterColumn(filterColumns[c], columnGroups[c], left + c * (CategoryWidth + Gap) + CategoryWidth * 0.5f,
                              headerTop - ButtonHeight - Gap);
        }

        // Header: how many parts are left.
        float headerY = headerTop - HeaderHeight * 0.5f;
        int remaining = _entries.Sum(e => e.remaining), total = _entries.Sum(e => e.total);
        MenuStyle.CreateText(_panel.Content, $"{remaining} of {total} parts left",
            new Vector3(gridLeft + gridWidth * 0.5f, headerY, -0.001f), new Vector2(gridWidth, 0.012f),
            TextAlignmentOptions.Left);

        float gridTop = headerTop - HeaderHeight;
        if (shown.Count == 0 || page == null)
        {
            MenuStyle.CreateText(_panel.Content, "Every part has been used!",
                new Vector3(gridLeft + gridWidth * 0.5f, gridTop - _cellSize * 0.5f, -0.001f),
                new Vector2(gridWidth - 0.02f, 0.016f));
        }
        else
        {
            float pitchY = _cellSize + PartPickerSettings.LabelBandHeight;
            foreach (PartGridLayout.Placement<Entry> placement in page.placements)
            {
                Entry entry = placement.item;
                float spanWidth = placement.columnSpan * _cellSize;
                float spanHeight = placement.rowSpan * pitchY - PartPickerSettings.LabelBandHeight;
                float centerX = gridLeft + placement.column * _cellSize + spanWidth * 0.5f;
                float rowTop = gridTop - placement.row * pitchY;
                float centerY = rowTop - spanHeight * 0.5f;
                var cellCenter = new Vector3(centerX, centerY, 0f);

                Brick brick = _sandbox.SpawnBrickWithColorCode(entry.part, entry.colorCode);
                float previewZ = Mathf.Min(_cellSize * 0.5f, spanHeight * 0.5f);
                PartPreviewSlot slot = PartPreviewSlot.Create(_panel.Content, entry.part.partId, cellCenter,
                    new Vector2(spanWidth, spanHeight), previewZ, brick, placement.scale);
                slot.Data = entry;
                slot.Selected += OnSlotSelected;
                _slots.Add(slot);
                _brickSlots[brick] = slot;

                // Quantity first, so it still shows when a long name is cut off.
                string count = entry.remaining > 0
                    ? $"<color=#50D2FF>{entry.remaining}x</color>"
                    : "<color=#777>0x</color>";
                var labelCenter = new Vector3(centerX,
                    rowTop - spanHeight - PartPickerSettings.LabelBandHeight * 0.5f, -0.001f);
                MenuStyle.CreatePartLabel(_panel.Content, $"{count} {entry.part.ShortName}",
                    labelCenter, new Vector2(spanWidth - 0.004f, PartPickerSettings.LabelBandHeight - 0.002f));
            }
        }

        if (pageCount > 1)
        {
            // Centered under the grid (and above the footer buttons).
            var holder = new GameObject("Part Pages").transform;
            holder.SetParent(_panel.Content, false);
            holder.localPosition = new Vector3(gridLeft + gridWidth * 0.5f, 0f, 0f);
            MenuStyle.AddPagingRow(holder, -size.y * 0.5f + FooterHeight + Margin + PagingHeight * 0.35f, gridWidth,
                                   _page, pageCount, p => { _page = p; Rebuild(); });
        }

        // Separate Model and Finish Model, side by side at the bottom left under the filters.
        float footerY = -size.y * 0.5f + Margin + ButtonHeight * 0.5f;
        MenuButton separate = MenuButton.Create(_panel.Content, "Separate Model",
            new Vector3(left + FooterButtonWidth * 0.5f, footerY, 0f),
            new Vector2(FooterButtonWidth, ButtonHeight), MenuStyle.Button, "Separate Model");
        separate.Clicked += SeparateModel;
        MenuButton finish = MenuButton.Create(_panel.Content, "Finish Model",
            new Vector3(left + FooterButtonWidth + Gap + FooterButtonWidth * 0.5f, footerY, 0f),
            new Vector2(FooterButtonWidth, ButtonHeight), MenuStyle.ButtonActive, "Finish Model");
        _finishPanelButton = finish;
        finish.Clicked += OnFinishClicked;
        RefreshFinishButton();
    }

    void AddToggle(string label, bool selected, float width, ref float x, float y, System.Action onClick)
    {
        MenuButton button = MenuButton.Create(_panel.Content, label, new Vector3(x + width * 0.5f, y, 0f),
                                              new Vector2(width, 0.02f), MenuStyle.Button, label);
        button.SetSelected(selected);
        button.Clicked += onClick;
        x += width + 0.004f;
    }

    void AddHeading(string text, float start, float end, float y)
    {
        TextMeshPro label = MenuStyle.CreateText(_panel.Content, text,
            new Vector3((start + end) * 0.5f, y, -0.001f), new Vector2(end - start, 0.01f));
        label.color = MenuStyle.Muted;
    }

    // "All" plus every group of this filter that still has parts left among those the other filters let through.
    List<string> VisibleGroups(Filter filter)
    {
        var groups = new List<string> { AllCategory };
        var left = new HashSet<string>(_entries
            .Where(e => e.remaining > 0 && Filters.All(f => f == filter || f.Passes(e)))
            .Select(filter.groupOf));
        groups.AddRange(filter.groups.Where(left.Contains));
        return groups;
    }

    static string ColorGroup(int colorCode) => "c" + colorCode;

    // The Type and Color switches across the top of the filter columns.
    void BuildFilterToggles(float left, float width, float y)
    {
        Filter[] filters = Filters;
        float buttonWidth = (width - Gap * (filters.Length - 1)) / filters.Length;
        for (int i = 0; i < filters.Length; i++)
        {
            Filter filter = filters[i];
            MenuTextButton toggle = MenuTextButton.Create(_panel.Content, filter.name,
                new Vector3(left + i * (buttonWidth + Gap) + buttonWidth * 0.5f, y, 0f),
                new Vector2(buttonWidth, ButtonHeight));
            toggle.SetSelected(filter.on);
            toggle.Clicked += () =>
            {
                filter.on = !filter.on;
                filter.Reset();
                PlayerPrefs.SetInt(filter.prefsKey, filter.on ? 1 : 0);
                PlayerPrefs.Save();
                _page = 0;
                Rebuild();
            };
        }
    }

    void BuildFilterColumn(Filter filter, List<string> groups, float x, float top)
    {
        int pageCount = Mathf.Max(1, Mathf.CeilToInt(groups.Count / (float)CategoriesPerPage));
        filter.page = Mathf.Clamp(filter.page, 0, pageCount - 1);

        float y = top - ButtonHeight * 0.5f;
        foreach (string group in groups.Skip(filter.page * CategoriesPerPage).Take(CategoriesPerPage))
        {
            string label;
            Color? swatch = null;
            if (group == AllCategory)
                label = filter.allLabel;
            else if (filter == _color)
            {
                int code = int.Parse(group.Substring(1));
                label = LDrawColors.TryGet(code, out Color color, out string name) ? name : $"Color {code}";
                swatch = LDrawColors.Get(code);
            }
            else
                label = Sandbox.Plural(group);

            MenuButton button = MenuButton.Create(_panel.Content, group, new Vector3(x, y, 0f),
                                                  new Vector2(CategoryWidth, ButtonHeight), MenuStyle.Button, label);
            if (swatch.HasValue)
            {
                // A chip of the color on the button's left, with the name moved over to make room.
                float chip = ButtonHeight * 0.6f;
                MenuStyle.CreateBox(button.transform, "Swatch",
                    new Vector3(-CategoryWidth * 0.5f + chip * 0.5f + 0.003f, 0f, -MenuButton.Depth * 0.5f - 0.0004f),
                    new Vector3(chip, chip, 0.0005f), swatch.Value);
                RectTransform rect = button.Label.rectTransform;
                rect.sizeDelta = new Vector2(rect.sizeDelta.x - chip - 0.004f, rect.sizeDelta.y);
                rect.localPosition += new Vector3((chip + 0.004f) * 0.5f, 0f, 0f);
            }
            button.SetSelected(group == filter.selected);
            button.Clicked += () => { filter.selected = group; _page = 0; Rebuild(); };
            y -= ButtonHeight + Gap;
        }

        if (pageCount > 1)
        {
            var holder = new GameObject(filter.name + " Pages").transform;
            holder.SetParent(_panel.Content, false);
            holder.localPosition = new Vector3(x, 0f, 0f);
            MenuStyle.AddPagingRow(holder, top - CategoriesPerPage * (ButtonHeight + Gap) - ButtonHeight * 0.5f,
                                   CategoryWidth, filter.page, pageCount, p => { filter.page = p; Rebuild(); });
        }
    }

    // ---------- Previews ----------

    void OnPreviewTaken(Brick brick, bool wholeGroupGrab)
    {
        if (!_brickSlots.TryGetValue(brick, out PartPreviewSlot slot))
            return;
        Entry entry = slot != null ? slot.Data as Entry : null;
        _brickSlots.Remove(brick);
        _slots.Remove(slot);
        if (slot != null)
            Destroy(slot.gameObject);

        if (entry == null)
            return;
        entry.remaining--;
        _built.Add(brick);

        // Grip: take every copy that's left. The extras follow the brick until it's let go.
        if (wholeGroupGrab && entry.remaining > 0)
        {
            var stack = new HeldStack { entry = entry, extra = entry.remaining };
            entry.remaining = 0;
            stack.label = MenuStyle.CreateText(null, $"x{stack.extra + 1}", Vector3.zero, new Vector2(0.03f, 0.012f));
            stack.label.color = new Color(0.6f, 0.85f, 1f);
            _heldStacks[brick] = stack;
        }

        if (_panel.IsOpen)
            Rebuild(); // updates the counts, and refills the cell if any are left
    }

    void OnSlotSelected(PartPreviewSlot slot, bool wholeGroupGrab, PointerEvent evt)
    {
        if (!(slot != null && slot.Data is Entry entry) || entry.remaining <= 0)
            return;

        int count = wholeGroupGrab ? entry.remaining : 1;
        entry.remaining -= count;

        Brick real = _sandbox.SpawnBrickWithColorCode(entry.part, entry.colorCode);
        real.IsPreview = false;
        real.MarkSpawnedFromMenu();
        real.transform.SetPositionAndRotation(slot.Preview.transform.position, slot.Preview.transform.rotation);
        real.transform.localScale = Vector3.one;
        _built.Add(real);

        if (count > 1)
            _pendingStacks[real] = (entry, count - 1);

        StartCoroutine(ZipToHand(real, evt));
        Rebuild();
    }

    IEnumerator ZipToHand(Brick brick, PointerEvent evt)
    {
        if (brick == null)
            yield break;

        RayInteractor ray = null;
        if (UniqueIdentifier.TryGetInstanceFromIdentifier(Context.Global.GetInstance(), evt.Identifier, out RayInteractor foundRay))
            ray = foundRay;
        Vector3 handPoint = ray != null ? ray.Origin : evt.Pose.position;
        int hand = WristInventory.ClosestHand(handPoint);
        if (hand < 0)
            hand = 0;
        Vector3 start = brick.transform.position;
        Vector3 target = WristInventory.HandPosition(hand);
        float duration = 0.25f, t = 0f;
        while (t < duration && brick != null)
        {
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / duration);
            float eased = k * k * (3f - 2f * k);
            brick.transform.position = Vector3.Lerp(start, target, eased);
            yield return null;
        }
        if (brick == null)
            yield break;
        brick.transform.position = target;
        brick.BeginRemoteHold(hand);
        StartCoroutine(ReleaseRemoteWhenUp(brick, hand));
        StartCoroutine(CreateStackWhenHeld(brick));
    }

    IEnumerator ReleaseRemoteWhenUp(Brick brick, int hand)
    {
        yield return null; // let the selection frame finish
        while (brick != null && brick.IsRemoteHeld && ControllerButtonHeld(hand))
            yield return null;
        if (brick != null)
            brick.EndRemoteHold();
    }

    static bool ControllerButtonHeld(int hand)
    {
        if (hand == 0)
            return OVRInput.Get(OVRInput.RawButton.LIndexTrigger) || OVRInput.Get(OVRInput.RawButton.LHandTrigger);
        return OVRInput.Get(OVRInput.RawButton.RIndexTrigger) || OVRInput.Get(OVRInput.RawButton.RHandTrigger);
    }

    IEnumerator CreateStackWhenHeld(Brick brick)
    {
        for (int i = 0; i < 30; i++)
        {
            if (brick == null || !_pendingStacks.ContainsKey(brick))
                yield break;
            if (Brick.Held.Contains(brick))
            {
                (Entry entry, int extra) = _pendingStacks[brick];
                _pendingStacks.Remove(brick);
                var stack = new HeldStack { entry = entry, extra = extra };
                stack.label = MenuStyle.CreateText(null, $"x{extra + 1}", Vector3.zero, new Vector2(0.03f, 0.012f));
                stack.label.color = new Color(0.6f, 0.85f, 1f);
                _heldStacks[brick] = stack;
                yield break;
            }
            yield return null;
        }

        // It never became held: put the extras back in the bin.
        if (brick != null && _pendingStacks.TryGetValue(brick, out (Entry entry, int extra) pending))
        {
            _pendingStacks.Remove(brick);
            pending.entry.remaining += pending.extra;
            if (_panel.IsOpen)
                Rebuild();
        }
    }

    // A whole stack let go at a wrist: the extras join it there as one "xN" slot.
    void OnStored(Brick brick, int hand)
    {
        if (!_heldStacks.TryGetValue(brick, out HeldStack stack))
            return;
        RemoveStack(brick);

        for (int i = 0; i < stack.extra; i++)
        {
            Brick copy = _sandbox.SpawnBrickWithColorCode(brick.part, brick.colorCode);
            copy.transform.position = new Vector3(0f, -100f, 0f); // out of sight until it's on the wrist
            _built.Add(copy);
            WristInventory.AddLoaded(hand, new List<Brick> { copy });
        }
    }

    void Update()
    {
        RefreshFinishButton();
        if (_panel != null && _panel.IsOpen)
            UpdateFocus();

        if (_heldStacks.Count == 0)
            return;

        foreach (Brick brick in _heldStacks.Keys.ToList())
        {
            HeldStack stack = _heldStacks[brick];
            if (brick == null)
            {
                RemoveStack(brick);
                continue;
            }

            // Let go somewhere other than a wrist: keep the one, the rest go back in the bin.
            if (!Brick.Held.Contains(brick))
            {
                stack.entry.remaining += stack.extra;
                RemoveStack(brick);
                if (_panel.IsOpen)
                    Rebuild();
            }
        }
    }

    // The "xN" label rides just above the stack in your hand, facing you.
    void LateUpdate()
    {
        if (_rebuildPending)
        {
            _rebuildPending = false;
            if (_panel != null && _panel.IsOpen)
            {
                ActionLog.Start("bin rebuild");
                Rebuild();
                ActionLog.End($"entries={_entries.Count}");
            }
        }

        Camera head = Camera.main;
        foreach (KeyValuePair<Brick, HeldStack> pair in _heldStacks)
        {
            if (pair.Key == null || pair.Value.label == null)
                continue;
            Transform label = pair.Value.label.transform;
            label.position = pair.Key.transform.TransformPoint(pair.Key.BodyBounds.center) + Vector3.up * 0.03f;
            if (head != null)
                label.rotation = Quaternion.LookRotation(label.position - head.transform.position, Vector3.up);
        }
    }

    void RemoveStack(Brick brick)
    {
        if (_heldStacks.TryGetValue(brick, out HeldStack stack) && stack.label != null)
            Destroy(stack.label.gameObject);
        _heldStacks.Remove(brick);
    }

    // A set part dropped in the trash goes back into the bin (a whole held stack goes back too).
    void OnTrashed(Brick brick)
    {
        if (brick == null)
            return;
        if (brick.IsLockedBody)
        {
            ReturnPieces(brick.Locked.pieces.Where(p => p.fromSet).Select(p => (p.part, p.colorCode)));
            return;
        }
        if (!_built.Remove(brick))
            return;
        Entry entry = _entries.Find(e => e.part == brick.part && e.colorCode == brick.colorCode);
        if (entry == null)
            return;

        int returned = 1;
        if (_heldStacks.TryGetValue(brick, out HeldStack stack))
        {
            returned += stack.extra;
            RemoveStack(brick);
        }
        entry.remaining = Mathf.Min(entry.total, entry.remaining + returned);
        RequestRebuild();
    }

    void ClearPreviews()
    {
        _focused = null;
        foreach (PartPreviewSlot slot in _slots)
        {
            if (slot != null)
                Destroy(slot.gameObject);
        }
        _slots.Clear();
        _brickSlots.Clear();
    }

    static int CategoryRank(string category)
    {
        int index = System.Array.IndexOf(CategoryOrder, category);
        return index >= 0 ? index : CategoryOrder.Length;
    }
}
