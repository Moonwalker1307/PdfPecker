using PdfPecker.Css;
using PdfPecker.Html;
using BreakAfter = PdfPecker.Layout.InlineLayout.BreakAfter;
using Item = PdfPecker.Layout.InlineLayout.Item;
using ItemKind = PdfPecker.Layout.InlineLayout.ItemKind;

namespace PdfPecker.Layout;

/// <summary>Automatic table layout (column widths from cell content), row pagination, intrinsic sizes.</summary>
internal sealed partial class LayoutEngine
{
    private sealed class CellModel
    {
        public Element Td = null!;
        public int Row, Col, ColSpan = 1, RowSpan = 1;
        public float Min, Max;          // border-box intrinsic widths
        public float CollapsedT, CollapsedB, CollapsedL, CollapsedR; // resolved collapsed borders on each side
        // With collapsed borders, the sides whose winning border at the cell's first row and column is its own, and
        // those where it is a row's, a row group's or the table's: resolved once, as drawing each cell asked again.
        public int SelfSides, ForeignSides;
        public float FixedWidth = -1;   // specified absolute border-box width
        public float PercentWidth = -1;

        // Per layout pass.
        public float Top, NeededH, ContentH; // ContentH: what the content needs, without the cell's own height
        public int OpsStart, OpsEnd;
        public GroupOp? Group;
        public float X, W;
        public CbFrame? Frame; // a positioned cell's absolutely positioned boxes, laid out once the row's height is known
    }

    private sealed class RowModel
    {
        public Element Tr = null!;
        public Element? Group; // the thead, tbody or tfoot the row is in
        public List<CellModel> Cells = null!;  // cells starting in this row
        // Cells (any start row) ending in this row. In a table where no cell spans rows these are the row's own cells,
        // and it is the same list.
        public List<CellModel> Ending = null!;
    }

    /// <summary>
    /// The cell covering each row and column of a table. A table whose rows times columns are many is stored by the
    /// places its cells cover: one row of thousands of cells in a table of thousands of rows would otherwise take a
    /// gigabyte of empty places.
    /// </summary>
    private sealed class CellGrid
    {
        private const int MaxDenseCells = 1 << 20;

        private readonly int _cols;
        private readonly CellModel?[]? _dense;
        private readonly Dictionary<long, CellModel>? _sparse;

        public CellGrid(int rows, int cols)
        {
            _cols = cols;
            if ((long)rows * cols <= MaxDenseCells) _dense = new CellModel?[rows * cols];
            else _sparse = new Dictionary<long, CellModel>();
        }

        public CellModel? this[int r, int c]
        {
            get => _dense != null ? _dense[r * _cols + c] : _sparse!.GetValueOrDefault((long)r * _cols + c);
            set
            {
                if (_dense != null) _dense[r * _cols + c] = value;
                else if (value != null) _sparse![(long)r * _cols + c] = value;
                else _sparse!.Remove((long)r * _cols + c);
            }
        }
    }

    private sealed class TableModel
    {
        public readonly List<Element> Captions = new();
        public readonly List<RowModel> Rows = new();
        public int ColCount;
        public int HeadCount; // leading rows that come from <thead>
        public int FootCount; // trailing rows that come from <tfoot>
        public float FootReserve; // per layout pass: room the footer repeated at the bottom of each page takes, or 0
        public bool MayMoveTable; // per layout pass: the whole table may start on the next page instead of its first row
        public int TopPage;       // per layout pass: the page (or column) the table's border box starts on
        // While the rows kept with a row are measured (see KeptRunHeight): the first row of them. A cell that starts
        // above it and ends among them has not been laid out in this measuring, so it is neither counted nor finished.
        public int MeasuredFrom;
        public float? TableMove;  // set when it should: how far the first row missed fitting on the page
        public bool Rtl;      // direction: rtl, so the first column is on the right
        public float[] ColMin = Array.Empty<float>(), ColMax = Array.Empty<float>();
        public float[] ColFixed = Array.Empty<float>(), ColPct = Array.Empty<float>();
        public float[] ColSpecFixed = Array.Empty<float>(), ColSpecPct = Array.Empty<float>(); // from <col> only
        public uint[]? ColBackground, ColGroupBackground; // the background colours of <col> and <colgroup>, else null
        // With collapsed borders, the <col> and the <colgroup> of each column, whose borders join in; null without any.
        public ComputedStyle?[]? ColStyle;
        public Element?[]? ColGroup;
        public float[]? RowExtra; // per layout pass: height each row gets on top of its content, to fill the table's height
        // Per layout pass: the height each row gets on top of its content from the cells spanning it, and whether that is
        // known yet for the row (see ShareSpanHeights).
        public float[]? SpanExtra;
        public bool[]? SpanShared;
        public bool DefiniteHeight; // per layout pass: the table's height is a length or a percentage that resolves
        public CellGrid Grid = new(0, 0); // the cell covering each row and column
        // With collapsed columns, the table as it is with them, which shares out the widths, and the columns that stay.
        public TableModel? Uncollapsed;
        public int[]? KeptColumns;
        public ComputedStyle TableStyle = null!;
        public int WholeTableSides; // with collapsed borders, the sides of its own border the table draws whole
        public readonly List<TableBreak> Breaks = new(); // per layout pass, with collapsed borders: where rows moved to the next page
    }

    /// <summary>
    /// A page a collapsed table stops on before a row moves to the next page: its body ends at <see cref="BodyEnd"/>, and
    /// the table at <see cref="End"/>, under the footer repeated there or under the last row, as Chrome closes it on every
    /// page. It goes on at <see cref="PageTop"/> with its body at <see cref="Resume"/>, under the repeated header. Without
    /// a footer, the border under the last row is <see cref="EdgeHalf"/> wide on each side of <see cref="End"/>.
    /// </summary>
    private readonly record struct TableBreak(float BodyEnd, float End, float EdgeHalf, bool Footer, float PageTop, float Resume);

    private readonly Dictionary<Element, TableModel> _tables = new();
    private readonly Dictionary<Element, TableModel> _uncollapsedTables = new(); // see TableModel.Uncollapsed

    /// <summary>
    /// How many layouts of table rows are in progress whose drawing is thrown away and only their heights are used:
    /// the rows a table with a height measures before sharing that height out, and the first layout of a row whose
    /// cells have percentage heights inside.
    /// </summary>
    private int _measuringRows;

    /// <summary>How many tables are being laid out around the current point.</summary>
    private int _tableDepth;

    /// <summary>
    /// The deepest nested table whose rows are measured before they are laid out: to share the table's height out
    /// over them, or to resolve percentage heights in their cells. Measuring lays out everything inside the rows, and
    /// each level measured the levels inside it again, so the work grew with the square of the depth. Deeper tables
    /// lay their rows out once, at the height of their content, and so do all tables once the relayout budget is spent
    /// (see <see cref="MayLayOutAgain"/>), when rows also no longer move to the next page whole: a row of 7,000 cells
    /// in 25 tables of percentage height nested in each other was laid out 790 times.
    /// </summary>
    private const int MaxMeasuredTableNesting = 16;

    /// <summary>
    /// How many cells spanning rows are being laid out again around the current point (see
    /// <see cref="LayOutSpanningCellAgain"/>), and how deep in nested tables that happens: each level lays out the
    /// levels inside it again, so the work doubles with each, and cells nested deeper keep their first layout.
    /// </summary>
    private int _spanRelayouts;
    private const int MaxSpanRelayoutNesting = 2, MaxSpanRelayoutTableNesting = 4;

    /// <summary>The widest a table's columns grow to fit their percentages, as Chrome caps them.</summary>
    private const float MaxColumnsWidth = 1_000_000f;

    /// <summary>
    /// The keep-with-next probe of the table whose rows are being laid out, until its first content is placed (see
    /// <see cref="CanProbe"/>); null otherwise, and inside the cells, whose tables take a probe of their own.
    /// </summary>
    private KeepProbe? _rowProbe;

    /// <summary>
    /// The table whose footer is being repeated at the bottom of a page, while it is; null otherwise. With collapsed
    /// borders, its first footer row draws the border above it there (see <see cref="PaintBorrowedTop"/>).
    /// </summary>
    private TableModel? _repeatingFoot;

    // While a table row split across pages is laid out again: as in Chrome, the table's header repeats at the top of
    // each page after the first one the row is on, and its footer at the bottom of each page, so the row's content
    // leaves room for them there (see FlowStart and FlowEnd).
    private SplitRowRoom? _splitRow;

    private readonly record struct SplitRowRoom(int FirstPage, float Head, float Foot);

    /// <summary>
    /// The page's first flow position content may take: its start, below a header repeated over a split row and the
    /// top edges of the boxes around the content that clone their edges in each fragment.
    /// </summary>
    private float FlowStart(int page)
    {
        float start = _splitRow is { } r && page > r.FirstPage ? _grid.Start(page) + r.Head : _grid.Start(page);
        return _cloneRoom == null ? start : start + CloneHead(page);
    }

    private float SplitRowFoot(int page) => _splitRow is { } r && page >= r.FirstPage ? r.Foot : 0;

    /// <summary>
    /// Takes the rows and columns with <c>visibility: collapse</c> out of the table, as Chrome lays a table out on screen
    /// and as CSS 2.1 §17.5.5 says: they take no room, and a cell spanning them loses their share. A cell that lies only in
    /// removed rows or columns goes with them. (Chrome's print layout keeps collapsed rows; it removes columns.) With
    /// <paramref name="columns"/> false only the rows go. Returns the columns that stay when some columns went, else null.
    /// </summary>
    private static int[]? RemoveCollapsed(TableModel m, List<Element> cols, bool columns)
    {
        int n = m.ColCount, rows = m.Rows.Count;
        bool[]? colGone = null;
        int c = 0;
        foreach (var col in cols)
        {
            int span = Math.Max(1, ParseInt(col.GetAttribute("span"), 1));
            for (int k = 0; k < span && c < n; k++, c++)
                if (columns && col.Style.Collapsed) (colGone ??= new bool[n])[c] = true;
        }
        bool rowGone = false;
        foreach (var row in m.Rows) rowGone |= row.Tr.Style.Collapsed;
        if (colGone == null && !rowGone) return null;

        // Where each row and column, and the end of the table, lands once the collapsed ones are gone.
        var colAt = new int[n + 1];
        for (int i = 0; i < n; i++) colAt[i + 1] = colAt[i] + (colGone != null && colGone[i] ? 0 : 1);
        var rowAt = new int[rows + 1];
        for (int r = 0; r < rows; r++) rowAt[r + 1] = rowAt[r] + (m.Rows[r].Tr.Style.Collapsed ? 0 : 1);

        var old = m.Rows.ToArray();
        m.Rows.Clear();
        foreach (var row in old)
            if (!row.Tr.Style.Collapsed) m.Rows.Add(new RowModel { Tr = row.Tr, Group = row.Group, Cells = new(), Ending = new() });
        foreach (var row in old)
            foreach (var cell in row.Cells)
            {
                int r0 = rowAt[cell.Row], r1 = rowAt[Math.Min(rows, cell.Row + cell.RowSpan)];
                int c0 = colAt[Math.Min(n, cell.Col)], c1 = colAt[Math.Min(n, cell.Col + cell.ColSpan)];
                if (r1 == r0 || c1 == c0) continue;
                cell.Row = r0;
                cell.RowSpan = r1 - r0;
                cell.Col = c0;
                cell.ColSpan = c1 - c0;
                m.Rows[r0].Cells.Add(cell);
                m.Rows[r1 - 1].Ending.Add(cell);
            }
        // A cell that started in a removed row now starts in the next row, among cells further left.
        foreach (var row in m.Rows)
        {
            row.Cells.Sort(static (a, b) => a.Col.CompareTo(b.Col));
            row.Ending.Sort(static (a, b) => a.Col.CompareTo(b.Col));
        }
        m.HeadCount = rowAt[m.HeadCount];
        m.FootCount = rowAt[rows] - rowAt[rows - m.FootCount];
        m.ColCount = colAt[n];
        if (colGone == null) return null;
        var kept = new int[m.ColCount];
        for (int i = 0; i < n; i++)
            if (!colGone[i]) kept[colAt[i]] = i;
        return kept;
    }

    /// <summary>
    /// The bottom of a box from <paramref name="top"/> to <paramref name="bottom"/> once the room for a split row's
    /// repeated footer and header at each page break it crosses is added, as its size goes on below the header.
    /// </summary>
    private float PastSplitRowRoom(float top, float bottom)
    {
        if (!_paginate || _splitRow is not { } r) return bottom;
        // Past the body's end on a page, above the footer, the box goes on under the header on the next.
        for (int p = Math.Max(PageOf(top), r.FirstPage); bottom > FlowEnd(p) + Eps; p++)
        {
            // A page with no room below the repeated header takes none of the box, so the box would never end: in
            // columns of no height it went on adding pages until the float ran out. It keeps the size it has instead.
            if (FlowEnd(p + 1) - _grid.Start(p + 1) <= r.Head + Eps) break;
            bottom += _grid.Start(p + 1) - FlowEnd(p) + r.Head;
        }
        return bottom;
    }
    private int _rowAboveFoot; // the body row above the footer repeated on this page

    private TableModel GetTableModel(Element table, bool keepColumns = false)
    {
        var cache = keepColumns ? _uncollapsedTables : _tables;
        if (cache.TryGetValue(table, out var m)) return m;
        m = new TableModel();
        var head = new List<Element>();
        var body = new List<Element>();
        var foot = new List<Element>();
        var cols = new List<Element>();
        CollectTableParts(table, m, head, body, foot, cols);
        m.HeadCount = head.Count;
        m.FootCount = foot.Count;
        var trs = new List<Element>(head.Count + body.Count + foot.Count);
        trs.AddRange(head);
        trs.AddRange(body);
        trs.AddRange(foot);

        // The places that cells spanning rows take in the rows below their first, which is all a row asks about: its own
        // cells lie left of the place it looks at. A table without such cells keeps no record at all.
        List<List<bool>>? occupied = null;
        bool IsOccupied(int r, int c) => occupied != null && r < occupied.Count && c < occupied[r].Count && occupied[r][c];
        void Occupy(int r, int c)
        {
            occupied ??= new List<List<bool>>();
            while (occupied.Count <= r) occupied.Add(new List<bool>());
            var row = occupied[r];
            while (row.Count <= c) row.Add(false);
            row[c] = true;
        }

        m.Rows.Capacity = trs.Count;
        for (int r = 0; r < trs.Count; r++)
        {
            // A row's list is made as long as the row has cells, as it grew in steps that were thrown away.
            int cells = 0;
            foreach (var child in trs[r].Children)
                if (child is Element { Style.Display: Display.TableCell }) cells++;
            m.Rows.Add(new RowModel
            {
                Tr = trs[r],
                Group = trs[r].Parent is { Style.Display: Display.TableRowGroup or Display.TableHeaderGroup or Display.TableFooterGroup } g ? g : null,
                Cells = new List<CellModel>(cells),
            });
        }
        bool rowSpans = false;
        for (int r = 0; r < trs.Count; r++)
        {
            int col = 0;
            foreach (var child in trs[r].Children)
            {
                if (child is not Element td || td.Style == null || td.Style.Display != Display.TableCell) continue;
                if (td.Style.WritingModeTurn != trs[r].Style.WritingModeTurn) WrapOrthogonalCell(td, trs[r].Style);
                while (IsOccupied(r, col)) col++;
                int colspan = Math.Clamp(ParseInt(td.GetAttribute("colspan"), 1), 1, 1000);
                // As in HTML, a cell spans rows only within its own header, body or footer: those rows are laid out
                // on their own (the header and footer repeat on every page), so a cell reaching into another part
                // would be finished in rows that never laid it out.
                int groupEnd = r < head.Count ? head.Count : r < head.Count + body.Count ? head.Count + body.Count : trs.Count;
                int rowspan = ParseInt(td.GetAttribute("rowspan"), 1);
                if (rowspan <= 0 || r + rowspan > groupEnd) rowspan = groupEnd - r;
                var cell = new CellModel { Td = td, Row = r, Col = col, ColSpan = colspan, RowSpan = Math.Max(1, rowspan) };
                for (int rr = r + 1; rr < r + cell.RowSpan; rr++)
                    for (int cc = col; cc < col + colspan; cc++) Occupy(rr, cc);
                m.Rows[r].Cells.Add(cell);
                rowSpans |= cell.RowSpan > 1;
                col += colspan;
                if (col > m.ColCount) m.ColCount = col;
            }
        }
        // The cells ending in each row, in the order of their first rows.
        foreach (var row in m.Rows) row.Ending = rowSpans ? new List<CellModel>() : row.Cells;
        if (rowSpans)
            foreach (var row in m.Rows)
                foreach (var cell in row.Cells) m.Rows[cell.Row + cell.RowSpan - 1].Ending.Add(cell);

        if (RemoveCollapsed(m, cols, columns: !keepColumns) is { } kept)
        {
            m.KeptColumns = kept;
            m.Uncollapsed = GetTableModel(table, keepColumns: true);
        }
        m.TableStyle = table.Style;
        m.Grid = new CellGrid(m.Rows.Count, m.ColCount);
        foreach (var row in m.Rows)
            foreach (var cell in row.Cells)
                for (int rr = cell.Row; rr < cell.Row + cell.RowSpan && rr < m.Rows.Count; rr++)
                    for (int cc = cell.Col; cc < cell.Col + cell.ColSpan && cc < m.ColCount; cc++) m.Grid[rr, cc] = cell;
        m.Rtl = table.Style.Rtl;
        if (table.Style.BorderCollapse)
        {
            CollectColumnStyles(m, cols, keepColumns);
            ResolveCollapsedBorders(m);
            m.WholeTableSides = TableSides(m);
        }

        int n = m.ColCount;
        m.ColMin = new float[n];
        m.ColMax = new float[n];
        m.ColFixed = new float[n];
        m.ColPct = new float[n];
        for (int c = 0; c < n; c++) { m.ColFixed[c] = -1; m.ColPct[c] = -1; }

        // <col width="..."> hints.
        int colIndex = 0;
        foreach (var col in cols)
        {
            // A collapsed column was taken out of the table (see RemoveCollapsed).
            if (col.Style.Collapsed && !keepColumns) continue;
            int span = Math.Max(1, ParseInt(col.GetAttribute("span"), 1));
            var cs = col.Style;
            uint groupBg = col.Parent is { Style.Display: Display.TableColumnGroup } cg && cg != col ? cg.Style.BackgroundColor : 0;
            for (int k = 0; k < span && colIndex < n; k++, colIndex++)
            {
                if (CssColor.IsVisible(cs.BackgroundColor)) (m.ColBackground ??= new uint[n])[colIndex] = cs.BackgroundColor;
                if (CssColor.IsVisible(groupBg)) (m.ColGroupBackground ??= new uint[n])[colIndex] = groupBg;
                if (cs.Width.Unit == LengthUnit.Percent) m.ColPct[colIndex] = cs.Width.Value;
                else if (!cs.Width.IsAuto && cs.Width.Unit != LengthUnit.Calc) m.ColFixed[colIndex] = cs.Width.Value;
            }
        }

        m.ColSpecFixed = (float[])m.ColFixed.Clone();
        m.ColSpecPct = (float[])m.ColPct.Clone();

        float hs = table.Style.BorderCollapse ? 0 : table.Style.BorderSpacingH;
        var spanning = new List<CellModel>();
        foreach (var row in m.Rows)
        {
            foreach (var cell in row.Cells)
            {
                var cs = cell.Td.Style;
                var (mn, mx) = ContentIntrinsic(cell.Td);
                // With collapsed borders a cell owns half of each border it shares, as wide as the widest of them.
                float borders = table.Style.BorderCollapse ? (cell.CollapsedL + cell.CollapsedR) / 2 : cs.BorderLeft + cs.BorderRight;
                float frame = cs.PaddingLeft.Resolve(0) + cs.PaddingRight.Resolve(0) + borders;
                // As in Chrome, a max-width on a cell caps its min-content width as well as its max-content width and
                // its width, so a nowrap cell narrows and its text overflows or ends in an ellipsis; a min-width wider
                // than the content widens the cell's column, and wins over the max-width.
                float maxWidth = float.PositiveInfinity, minWidth = 0;
                if (!cs.MaxWidth.IsAuto && !cs.MaxWidth.IsPercent && cs.MaxWidth.Unit != LengthUnit.Calc)
                    maxWidth = cs.MaxWidth.Value + (cs.BorderBox ? 0 : frame);
                if (!cs.MinWidth.IsAuto && !cs.MinWidth.IsPercent && cs.MinWidth.Unit != LengthUnit.Calc)
                    minWidth = cs.MinWidth.Value + (cs.BorderBox ? 0 : frame);
                cell.Min = Math.Max(Math.Min(mn + frame, maxWidth), minWidth);
                cell.Max = Math.Max(Math.Min(mx + frame, maxWidth), cell.Min);
                // A width mixing a percentage with other units, such as calc(50% - 10px), is auto, as in Chrome.
                if (cs.Width.Unit == LengthUnit.Percent) cell.PercentWidth = cs.Width.Value;
                else if (!cs.Width.IsAuto && cs.Width.Unit != LengthUnit.Calc)
                {
                    cell.FixedWidth = Math.Max(Math.Min(cs.Width.Value + (cs.BorderBox ? 0 : frame), maxWidth), minWidth);
                    cell.Max = Math.Max(cell.Min, cell.FixedWidth);
                }
                if (cell.ColSpan == 1)
                {
                    int c = cell.Col;
                    m.ColMin[c] = Math.Max(m.ColMin[c], cell.Min);
                    m.ColMax[c] = Math.Max(m.ColMax[c], cell.Max);
                    if (cell.FixedWidth >= 0) m.ColFixed[c] = Math.Max(m.ColFixed[c], cell.FixedWidth);
                    if (cell.PercentWidth >= 0) m.ColPct[c] = Math.Max(m.ColPct[c], cell.PercentWidth);
                }
                else spanning.Add(cell);
            }
        }
        for (int c = 0; c < n; c++)
        {
            if (m.ColFixed[c] >= 0) m.ColMax[c] = Math.Max(m.ColMin[c], m.ColFixed[c]);
            if (m.ColMax[c] < m.ColMin[c]) m.ColMax[c] = m.ColMin[c];
        }
        // As in Chrome, cells that span fewer columns are shared out first, so a wider span sees what they asked for.
        spanning.Sort(static (a, b) => a.ColSpan.CompareTo(b.ColSpan));
        foreach (var cell in spanning) SpreadSpanningCell(m, cell, hs);
        // As in Chrome, percentages adding up to more than 100% are cut down from the last column that has one: the
        // first columns keep theirs and the rest get what is left of the 100%.
        float pctLeft = 100;
        for (int c = 0; c < n; c++)
        {
            if (m.ColPct[c] < 0) continue;
            m.ColPct[c] = Math.Min(m.ColPct[c], pctLeft);
            pctLeft -= m.ColPct[c];
        }

        cache[table] = m;
        return m;
    }

    private static void CollectTableParts(Element parent, TableModel m, List<Element> head, List<Element> body, List<Element> foot, List<Element> cols)
    {
        foreach (var child in parent.Children)
        {
            if (child is not Element e || e.Style == null) continue;
            switch (e.Style.Display)
            {
                case Display.TableCaption: m.Captions.Add(e); break;
                case Display.TableRow: body.Add(e); break;
                case Display.TableHeaderGroup: AddRows(e, head); break;
                case Display.TableFooterGroup: AddRows(e, foot); break;
                case Display.TableRowGroup: AddRows(e, body); break;
                case Display.TableColumn: cols.Add(e); break;
                case Display.TableColumnGroup:
                {
                    bool any = false;
                    foreach (var cc in e.Children)
                        if (cc is Element ce && ce.Style?.Display == Display.TableColumn) { cols.Add(ce); any = true; }
                    if (!any) cols.Add(e);
                    break;
                }
                case Display.None: break;
                default:
                    // Wrappers such as <form> around rows: look inside.
                    CollectTableParts(e, m, head, body, foot, cols);
                    break;
            }
        }

        static void AddRows(Element group, List<Element> rows)
        {
            foreach (var c in group.Children)
                if (c is Element tr && tr.Style?.Display == Display.TableRow) rows.Add(tr);
        }
    }

    /// <summary>
    /// Shares a cell spanning several columns out over them as Chrome does: a percentage width it has beyond the columns'
    /// own goes to the columns without one, in proportion to their max-content widths; its min-content and max-content
    /// widths widen the columns as a table that wide would size them (see <see cref="SpreadWidth"/>), so the columns
    /// with more content get more of it.
    /// </summary>
    private static void SpreadSpanningCell(TableModel m, CellModel cell, float hs)
    {
        int first = cell.Col, end = Math.Min(m.ColCount, cell.Col + cell.ColSpan);
        if (end <= first) return;
        float spacing = (end - first - 1) * hs;
        if (cell.PercentWidth >= 0)
        {
            float pct = 0, otherMax = 0;
            int others = 0;
            for (int c = first; c < end; c++)
            {
                if (m.ColPct[c] >= 0) pct += m.ColPct[c];
                else { otherMax += m.ColMax[c]; others++; }
            }
            float surplus = cell.PercentWidth - pct;
            if (surplus > 0 && others > 0)
                for (int c = first; c < end; c++)
                    if (m.ColPct[c] < 0) m.ColPct[c] = otherMax > 0 ? surplus * m.ColMax[c] / otherMax : surplus / others;
        }
        var min = SpreadWidth(m, first, end, Math.Max(0, cell.Min - spacing), constrained: true);
        for (int c = first; c < end; c++) m.ColMin[c] = Math.Max(m.ColMin[c], min[c - first]);
        var max = SpreadWidth(m, first, end, Math.Max(0, cell.Max - spacing), constrained: cell.FixedWidth >= 0);
        for (int c = first; c < end; c++) m.ColMax[c] = Math.Max(Math.Max(m.ColMin[c], m.ColMax[c]), max[c - first]);
    }

    /// <summary>
    /// The widths columns <paramref name="first"/> to <paramref name="end"/> take to fill <paramref name="target"/>,
    /// by Chrome's width distribution (css-tables-3 §3.9.3): from their min-content widths, percentage columns grow to
    /// their percentage first, then columns with a width to that width, then auto columns towards their max-content
    /// widths, each in proportion to how far it has to grow; past every max-content width the auto columns grow in
    /// proportion to it, or else the columns with a width (unless <paramref name="constrained"/>), or else the
    /// percentage columns in proportion to their percentage. Percentages resolve against the target.
    /// </summary>
    private static float[] SpreadWidth(TableModel m, int first, int end, float target, bool constrained)
    {
        int count = end - first;
        var w = new float[count];
        float minGuess = 0, pctGuess = 0, specGuess = 0, maxGuess = 0, pctGrow = 0, specGrow = 0, autoGrow = 0;
        float totalPct = 0, autoMax = 0, fixedMax = 0;
        int pctCols = 0, fixedCols = 0, autoCols = 0;
        for (int c = first; c < end; c++)
        {
            float mn = m.ColMin[c], mx = m.ColMax[c];
            minGuess += mn;
            if (m.ColPct[c] >= 0)
            {
                float p = PercentWidth(m, c, target);
                pctCols++;
                totalPct += m.ColPct[c];
                pctGuess += p; specGuess += p; maxGuess += p;
                pctGrow += p - mn;
            }
            else if (m.ColFixed[c] >= 0)
            {
                fixedCols++;
                fixedMax += mx;
                pctGuess += mn; specGuess += mx; maxGuess += mx;
                specGrow += mx - mn;
            }
            else
            {
                autoCols++;
                autoMax += mx;
                pctGuess += mn; specGuess += mn; maxGuess += mx;
                autoGrow += mx - mn;
            }
        }
        target = Math.Max(target, minGuess);
        for (int c = first; c < end; c++)
        {
            int i = c - first;
            float mn = m.ColMin[c], mx = m.ColMax[c];
            bool pct = m.ColPct[c] >= 0, isFixed = !pct && m.ColFixed[c] >= 0;
            if (target <= minGuess) w[i] = mn;
            else if (target <= pctGuess)
                w[i] = pct ? mn + (pctGrow > 0 ? (target - minGuess) * (PercentWidth(m, c, target) - mn) / pctGrow : (target - minGuess) / pctCols) : mn;
            else if (target <= specGuess)
                w[i] = pct ? PercentWidth(m, c, target)
                    : isFixed ? mn + (specGrow > 0 ? (target - pctGuess) * (mx - mn) / specGrow : (target - pctGuess) / fixedCols) : mn;
            else if (target <= maxGuess)
                w[i] = pct ? PercentWidth(m, c, target)
                    : isFixed || target == maxGuess ? mx
                    : mn + (autoGrow > 0 ? (target - specGuess) * (mx - mn) / autoGrow : (target - specGuess) / autoCols);
            else
            {
                float extra = target - maxGuess;
                w[i] = pct ? PercentWidth(m, c, target) : mx;
                if (autoCols > 0)
                {
                    if (!pct && !isFixed) w[i] += autoMax > 0 ? extra * mx / autoMax : extra / autoCols;
                }
                else if (fixedCols > 0 && !constrained)
                {
                    if (isFixed) w[i] += fixedMax > 0 ? extra * mx / fixedMax : extra / fixedCols;
                }
                else if (pct) w[i] += totalPct > 0 ? extra * m.ColPct[c] / totalPct : extra / pctCols;
            }
        }
        return w;
    }

    /// <summary>
    /// The columns' max-content width, as Chrome works it out for a table with percentage columns: wide enough that
    /// each percentage column gets its max-content width as its percentage of the table, and that the other columns
    /// get theirs from the percentage left over. Without percentage columns it is the sum of the max-content widths.
    /// </summary>
    private static float ColumnsMaxWidth(TableModel m)
    {
        float sum = 0, pctMax = 0, nonPct = 0, pctLeft = 100;
        for (int c = 0; c < m.ColCount; c++)
        {
            sum += m.ColMax[c];
            if (m.ColPct[c] > 0)
            {
                pctMax = Math.Max(pctMax, m.ColMax[c] * 100f / m.ColPct[c]);
                pctLeft -= m.ColPct[c];
            }
            else nonPct += m.ColMax[c];
        }
        // Columns without a percentage in a table whose percentages add up to 100% make it as wide as it can be.
        if (nonPct > 0) nonPct = pctLeft > 0.01f ? nonPct * 100f / pctLeft : MaxColumnsWidth;
        return Math.Min(MaxColumnsWidth, Math.Max(sum, Math.Max(pctMax, nonPct)));
    }

    private static bool HasPercentColumn(TableModel m)
    {
        for (int c = 0; c < m.ColCount; c++)
            if (m.ColPct[c] >= 0) return true;
        return false;
    }

    /// <summary>A percentage column's width in <paramref name="basis"/>, never below its min-content width.</summary>
    private static float PercentWidth(TableModel m, int c, float basis) => Math.Max(m.ColMin[c], m.ColPct[c] * basis / 100f);

    private static int ParseInt(string? s, int fallback) => Invariant.TryParseInt(s, out int v) ? v : fallback;

    /// <summary>Distributes the available width over the columns, CSS auto table layout style.</summary>
    private static float[] AllocateColumns(TableModel m, float avail, bool widthSpecified)
    {
        int n = m.ColCount;
        var w = new float[n];
        float pctTotal = 0;
        for (int c = 0; c < n; c++)
        {
            if (m.ColPct[c] < 0) continue;
            w[c] = Math.Max(m.ColMin[c], m.ColPct[c] * Math.Max(avail, 0) / 100f);
            pctTotal += w[c];
        }
        float remaining = avail - pctTotal;
        float sumMin = 0, sumMax = 0, sumMaxFlexible = 0;
        int flexible = 0, autoCount = 0;
        for (int c = 0; c < n; c++)
        {
            if (m.ColPct[c] >= 0) continue;
            autoCount++;
            sumMin += m.ColMin[c];
            sumMax += m.ColMax[c];
            if (m.ColFixed[c] < 0) { sumMaxFlexible += m.ColMax[c]; flexible++; }
        }
        if (pctTotal > 0 && remaining < sumMin)
        {
            ShrinkPercentColumns(m, w, avail);
            return w;
        }
        if (autoCount == 0)
        {
            // As in Chrome, a table with a width whose columns all have percentages adding up to less than 100% still
            // fills that width: the percentage columns share the rest in proportion to their percentages.
            float pctSum = 0;
            for (int c = 0; c < n; c++) pctSum += m.ColPct[c];
            if (widthSpecified && remaining > 0.01f && pctSum > 0)
                for (int c = 0; c < n; c++)
                    w[c] += remaining * m.ColPct[c] / pctSum;
            return w;
        }

        float target = widthSpecified || sumMax > remaining ? remaining : sumMax;
        if (target >= sumMax)
        {
            float extra = target - sumMax;
            for (int c = 0; c < n; c++)
            {
                if (m.ColPct[c] >= 0) continue;
                w[c] = m.ColMax[c];
                if (extra <= 0) continue;
                if (flexible > 0)
                {
                    if (m.ColFixed[c] >= 0) continue;
                    w[c] += sumMaxFlexible > 0 ? extra * m.ColMax[c] / sumMaxFlexible : extra / flexible;
                }
                else
                {
                    w[c] += sumMax > 0 ? extra * m.ColMax[c] / sumMax : extra / autoCount;
                }
            }
        }
        else if (target >= sumMin)
        {
            // As in Chrome, columns with a width grow from their minimum to that width first; only then do the other
            // columns grow from their minimum towards their content's width.
            float sumSpecified = 0;
            for (int c = 0; c < n; c++)
                if (m.ColPct[c] < 0) sumSpecified += m.ColFixed[c] >= 0 ? m.ColMax[c] : m.ColMin[c];
            bool fixedReached = target >= sumSpecified;
            float from = fixedReached ? sumSpecified : sumMin, range = (fixedReached ? sumMax : sumSpecified) - from;
            for (int c = 0; c < n; c++)
            {
                if (m.ColPct[c] >= 0) continue;
                bool grows = (m.ColFixed[c] >= 0) != fixedReached;
                if (m.ColFixed[c] >= 0 && fixedReached) w[c] = m.ColMax[c];
                else w[c] = m.ColMin[c] + (grows && range > 0 ? (m.ColMax[c] - m.ColMin[c]) * (target - from) / range : 0);
            }
        }
        else
        {
            // As in Chrome, a table is never narrower than its columns' min-content widths: a long word or URL widens it
            // past its width or its container instead of overflowing its cell.
            for (int c = 0; c < n; c++)
                if (m.ColPct[c] < 0) w[c] = m.ColMin[c];
        }
        return w;
    }

    /// <summary>
    /// Fits percentage columns that leave the other columns less than their min-content widths, as Chrome does
    /// (css-tables-3 §3.9.3): the other columns keep their min-content widths, and the percentage columns share what is
    /// left above their own min-content widths in proportion to how far their percentage takes them past it.
    /// <paramref name="w"/> holds the percentage columns' widths on entry.
    /// </summary>
    private static void ShrinkPercentColumns(TableModel m, float[] w, float avail)
    {
        int n = m.ColCount;
        float minTotal = 0, grow = 0;
        for (int c = 0; c < n; c++)
        {
            minTotal += m.ColMin[c];
            if (m.ColPct[c] >= 0) grow += w[c] - m.ColMin[c];
        }
        float room = Math.Max(0, avail - minTotal);
        for (int c = 0; c < n; c++)
            w[c] = m.ColMin[c] + (m.ColPct[c] >= 0 && grow > 0 ? room * (w[c] - m.ColMin[c]) / grow : 0);
    }

    /// <summary>
    /// Column widths for table-layout: fixed (CSS 2.1 §17.5.2.1): from the columns' and the first row's widths only,
    /// whatever the content. Columns without a width share what is left equally; when every column has a width, the
    /// rest is shared in proportion. Content that does not fit overflows its cell.
    /// </summary>
    private static float[] FixedColumns(TableModel m, float avail)
    {
        int n = m.ColCount;
        var w = new float[n];
        var set = new bool[n];
        avail = Math.Max(avail, 0);
        // <col> widths first, then the cells of the first row.
        for (int c = 0; c < n; c++)
        {
            if (m.ColSpecPct[c] >= 0) { w[c] = m.ColSpecPct[c] * avail / 100f; set[c] = true; }
            else if (m.ColSpecFixed[c] >= 0) { w[c] = m.ColSpecFixed[c]; set[c] = true; }
        }
        if (m.Rows.Count > 0)
        {
            foreach (var cell in m.Rows[0].Cells)
            {
                float cw = cell.PercentWidth >= 0 ? cell.PercentWidth * avail / 100f : cell.FixedWidth;
                if (cw < 0) continue;
                int first = cell.Col, end = Math.Min(n, cell.Col + cell.ColSpan);
                bool free = true;
                for (int c = first; c < end; c++) free &= !set[c];
                if (!free) continue;
                for (int c = first; c < end; c++) { w[c] = cw / (end - first); set[c] = true; }
            }
        }
        float used = 0;
        int unset = 0;
        for (int c = 0; c < n; c++) { if (set[c]) used += w[c]; else unset++; }
        float rest = avail - used;
        if (unset > 0)
        {
            for (int c = 0; c < n; c++) if (!set[c]) w[c] = Math.Max(0, rest / unset);
        }
        else if (rest > 0 && n > 0)
        {
            for (int c = 0; c < n; c++) w[c] += used > 0 ? rest * w[c] / used : rest / n;
        }
        return w;
    }

    /// <summary>The columns of a table on one kind of page: their left edges (and the right end) and widths.</summary>
    private sealed record TableColumns(float[] ColX, float[] Widths);

    private float LayoutTable(Element table, float x, float y, float availW, PageBox? pages = null)
    {
        // A table counts as a box laid out, as its cells do: tables nested in each other without cells, each moved to
        // the next page whole and so laid out again, doubled the work at every level and never reached the relayout
        // budget, which only their cells and text count.
        _boxLayouts++;
        var s = table.Style;
        var probe = _childProbe;
        _childProbe = null;
        var outerProbe = _rowProbe;
        _rowProbe = null;
        if (table.Id != null) SetAnchor(table.Id, y);
        if (table.LayoutKey != null) SetAnchor(table.LayoutKey, y);
        var m = GetTableModel(table);
        bool collapse = s.BorderCollapse;
        float hs = collapse ? 0 : s.BorderSpacingH, vs = collapse ? 0 : s.BorderSpacingV;
        var (bx, boxW, frameT, frameB, frameH, colX, widths) = TableGeometry(table, m, x, availW);
        // The table's own percentage height resolves against its containing block; what is inside it (captions, rows
        // and cells) does not see that block.
        float? cbH = HeightBasis(table);
        var outerCb = _cbHeight;
        _cbHeight = null;
        m.Rtl = s.Rtl;

        // On pages of different widths, as in Chrome, the table is sized again for each page and its rows take the
        // columns of the page they are on.
        TableColumns[]? pageColumns = null;
        PageBox? tableBox = null;
        if (pages != null)
        {
            pageColumns = new TableColumns[3];
            tableBox = new PageBox();
            for (int k = 0; k < 3; k++)
            {
                var g = TableGeometry(table, m, pages.X[k], pages.W[k]);
                pageColumns[k] = new TableColumns(g.ColX, g.Widths);
                tableBox.BX[k] = tableBox.X[k] = g.Bx;
                tableBox.BW[k] = tableBox.W[k] = g.BoxW;
                tableBox.AW[k] = pages.W[k];
            }
            if (!tableBox.Varies) pageColumns = null;
        }

        int startOps = _ops.Count;
        float startY = y;
        float tableTop, cy;
        float? tableH;
        GroupOp tableGroup;
        // As in Chrome, when the first row does not fit on the page, the table starts on the next page with its
        // header, rather than leaving the header (and the footer) behind on their own.
        // In columns, a table nested deeper than a box kept whole may be (see MaxKeptWholeNesting) moves neither whole
        // nor by row to the next column: each level laid the levels inside it out again for every column it tried, and
        // balancing repeated that for each height, so the work grew with the cube of the depth. On pages too: a table
        // whose header crosses the page end moves whole and lays out the tables in it again, which doubled the work
        // per level, times the rows of the innermost header.
        bool mayMove = _tableDepth < MaxKeptWholeNesting;
        m.MayMoveTable = mayMove && _paginate && !AtPageTop(startY);
        _tableDepth++;
        // Collapsed borders belong to the cells, which are not cloned.
        bool cloned = s.BoxDecorationClone && _paginate && !collapse;
        while (true)
        {
            foreach (var caption in m.Captions)
                if (!caption.Style.CaptionBottom) y = LayoutCaption(caption, bx, y, boxW);

            tableTop = y;
            m.TopPage = PageOf(tableTop);
            tableGroup = new GroupOp { Reach = bx + boxW };
            _ops.Add(tableGroup);
            cy = y + frameT + (m.Rows.Count > 0 ? vs : 0);

            m.RowExtra = null;
            m.SpanExtra = null;
            m.SpanShared = null;
            tableH = TableHeight(s, boxW, frameH, frameT + frameB, cbH);
            m.DefiniteHeight = HeightOf(s.Height, cbH) != null;
            // Inside rows that are only measured, a table is as tall without sharing out its height over its rows (it
            // is at least that height either way), so it is not laid out twice for that: with tables nested in each
            // other, each level would double the work.
            if (tableH is float th && m.Rows.Count > 0 && _measuringRows == 0 && _tableDepth <= MaxMeasuredTableNesting && MayLayOutAgain)
                m.RowExtra = RowExtras(m, th - frameT - frameB - vs, colX, widths, hs, vs, collapse);
            // A caption comes before the rows, and the probe is not handed to it. In columns that are being balanced,
            // the breaks of the rows that the probe would skip count for the balancing even when the layout is thrown
            // away.
            m.FootReserve = FootReserve(m, cy, colX, widths, hs, vs, collapse);
            _rowProbe = m.Captions.Count == 0 && _columnNotes == null ? probe : null;
            m.TableMove = null;
            m.Breaks.Clear();
            // box-decoration-break: clone gives each fragment of a table with separate borders its own border, padding
            // and border spacing, which its rows leave room for.
            var cloneRoom = cloned ? CloneRoomFor(cy, frameT + vs, frameB + vs) : null;
            // A table that keeps no room for its edges is sliced, as a block box is.
            if (cloned && cloneRoom == null && frameT + frameB + 2 * vs > Eps) cloned = false;
            if (cloneRoom != null) _cloneRoom = cloneRoom;
            try
            {
                for (int r = 0; r < m.Rows.Count; r++)
                {
                    float keep = mayMove && StartsKeptRun(m, r) ? KeptRunHeight(m, r, cy, colX, widths, hs, vs, collapse) : 0;
                    cy = LayoutRow(m, r, cy, colX, widths, hs, vs, collapse, allowMove: mayMove, pageColumns, keep) + vs;
                    // The first content is past the chain's page: the chain moves and lays the table out again, so the
                    // rest of this layout would be thrown away.
                    if (probe is { Done: true } || m.TableMove != null) break;
                }
            }
            finally
            {
                if (cloneRoom != null) _cloneRoom = cloneRoom.Outer;
            }
            if (m.TableMove is not float shortage) break;
            Truncate(startOps);
            m.MayMoveTable = false;
            _columnNotes?.Break(PageOf(startY), startY, shortage);
            y = NextPage(startY);
            if (table.Id != null) SetAnchor(table.Id, y);
            if (table.LayoutKey != null) SetAnchor(table.LayoutKey, y);
        }
        _tableDepth--;
        m.MayMoveTable = false;
        _rowProbe = outerProbe;
        m.RowExtra = null;
        m.SpanExtra = null;
        m.SpanShared = null;
        m.FootReserve = 0;
        m.DefiniteHeight = false;
        _cbHeight = outerCb;

        // As in Chrome, the border spacing under the last row is dropped where a page or column break falls in it: the
        // table ends at the break, with its bottom edge before it when that fits there, else on the next page.
        if (m.Rows.Count > 0 && !cloned && BreakInSpacing(cy, vs))
        {
            float lastBottom = cy - vs, end = FlowEnd(PageOf(cy) - 1);
            if (lastBottom + frameB <= end + Eps) cy = Math.Max(lastBottom, end - frameB);
            else cy = frameB > Eps ? FlowStart(PageOf(cy)) : lastBottom;
        }

        float tableBottom = cy + frameB;
        if (tableH is float minBottom && tableBottom - tableTop < minBottom) tableBottom = tableTop + minBottom;
        // caption-side: bottom puts a caption under the table's border box.
        float bottom = tableBottom;
        foreach (var caption in m.Captions)
            if (caption.Style.CaptionBottom) bottom = LayoutCaption(caption, bx, bottom, boxW);
        int sides = collapse && m.Rows.Count > 0 ? m.WholeTableSides : BoxPainter.AllSides;
        if (cloned && PaintClonedFragments(tableGroup, s, pageColumns != null ? tableBox : null, bx, tableTop, boxW, tableBottom, availW))
        {
            // Painted fragment by fragment.
        }
        else if (collapse && m.Breaks.Count > 0)
            PaintTablePages(tableGroup, s, m, pageColumns != null ? tableBox : null, bx, boxW, availW, tableTop, tableBottom, frameB, sides);
        else if (pageColumns != null && !SameOnPages(tableBox!, tableTop, tableBottom))
            PaintOnPages(tableGroup, s, tableBox!, tableTop, tableBottom, sides, collapse);
        else BoxPainter.Paint(tableGroup, s, bx, tableTop, boxW, tableBottom - tableTop, _images, availW, sides, collapsedCell: collapse);
        m.Breaks.Clear();
        if (s.Anchor?.Names != null) NoteAnchor(table, tableGroup.Ops, tableGroup, bx, tableTop, boxW, tableBottom - tableTop);
        _lastBoxRight = bx + boxW;
        _lastBoxX = bx;
        _lastBoxTop = tableTop;
        _lastBoxW = boxW;
        _lastBoxH = tableBottom - tableTop;
        return bottom;
    }

    /// <summary>Lays out a table caption at <paramref name="y"/>, as wide as the table; returns the bottom of its margin.</summary>
    private float LayoutCaption(Element caption, float x, float y, float boxW)
    {
        var cs = caption.Style;
        return LayoutBlockBox(caption, x, y + cs.MarginTop.Resolve(boxW), boxW, shrinkToFit: false) + cs.MarginBottom.Resolve(boxW);
    }

    /// <summary>
    /// A table's border box and columns in a containing block <paramref name="availW"/> wide at <paramref name="x"/>,
    /// with the top and bottom of its frame (border and padding, or half the collapsed borders).
    /// </summary>
    private (float Bx, float BoxW, float FrameT, float FrameB, float FrameH, float[] ColX, float[] Widths) TableGeometry(Element table, TableModel m, float x, float availW)
    {
        var s = table.Style;
        bool collapse = s.BorderCollapse;
        float hs = collapse ? 0 : s.BorderSpacingH;
        float ml = s.MarginLeft.Resolve(availW), mr = s.MarginRight.Resolve(availW);
        float frameL, frameR, frameT, frameB;
        if (collapse)
        {
            var (t, b, l, r) = CollapsedOuterBorders(m, s);
            frameL = l / 2; frameR = r / 2; frameT = t / 2; frameB = b / 2;
        }
        else
        {
            frameL = s.BorderLeft + s.PaddingLeft.Resolve(availW);
            frameR = s.BorderRight + s.PaddingRight.Resolve(availW);
            frameT = s.BorderTop + s.PaddingTop.Resolve(availW);
            frameB = s.BorderBottom + s.PaddingBottom.Resolve(availW);
        }
        int n = m.ColCount;
        float gridSpace = n > 0 ? (n + 1) * hs : 0; // an empty table has no border spacing, as in Chrome
        // As in Chrome, collapsed columns share the width out with the others and then leave, taking their share.
        var wm = m.Uncollapsed ?? m;
        float allocSpace = wm.ColCount > 0 ? (wm.ColCount + 1) * hs : 0;
        bool specified = !s.Width.IsAuto;
        float frameH = frameL + frameR, frameV = frameT + frameB;
        // aspect-ratio and an auto width: a fixed height (or a min-height wider than the content) sets the width as a
        // specified one would; a max-height only narrows the room the columns get. Neither makes the table narrower
        // than its columns' min-content widths, which the intrinsic widths already include.
        float ratioW = -1, ratioMax = float.PositiveInfinity;
        if (!specified && s.AspectRatio > 0)
        {
            var (tableMin, tableMax) = Intrinsic(table);
            if (ClampedHeight(s) is float h) ratioW = Math.Max(RatioWidth(s, h, frameH, frameV) + frameH, tableMin);
            else
            {
                var (tmin, tmax) = TransferredWidthLimits(s, frameH, frameV);
                ratioMax = Math.Max(tmax + frameH, tableMin);
                if (tmin > 0 && tableMax <= tmin + frameH + 0.01f) ratioW = tmin + frameH;
            }
        }
        float avail;
        if (specified || ratioW >= 0)
        {
            float tw = ratioW;
            if (specified)
            {
                tw = s.Width.Resolve(availW);
                if (!s.BorderBox) tw += frameH;
            }
            avail = tw - frameH - allocSpace;
            specified = true;
        }
        else avail = Math.Min(availW - ml - mr, ratioMax) - frameH - allocSpace;
        if (!s.MaxWidth.IsAuto) avail = Math.Min(avail, s.MaxWidth.Resolve(availW) - frameL - frameR - allocSpace);
        // As in Chrome, a table of auto width with percentage columns is as wide as their percentages need (when there
        // is room), and its columns then share that width as they would a specified one.
        bool fill = specified;
        if (!specified && HasPercentColumn(wm))
        {
            avail = Math.Min(avail, ColumnsMaxWidth(wm));
            fill = true;
        }

        var widths = KeptColumns(m, specified && s.TableLayoutFixed ? FixedColumns(wm, avail) : AllocateColumns(wm, avail, fill));
        float contentW = gridSpace;
        foreach (var cw in widths) contentW += cw;
        // As in Chrome, a table is at least as wide as its captions' min-content widths: the columns share the rest.
        if (m.Captions.Count > 0 && !(specified && s.TableLayoutFixed))
        {
            float captionMin = 0;
            foreach (var caption in m.Captions)
                captionMin = Math.Max(captionMin, Intrinsic(caption).Min + InlineLayout.FixedHorizontalMargins(caption.Style));
            if (captionMin > contentW + frameH + 0.01f && n > 0)
            {
                widths = AllocateColumns(m, captionMin - frameH - gridSpace, widthSpecified: true);
                contentW = gridSpace;
                foreach (var cw in widths) contentW += cw;
            }
        }
        // A table without columns still has the width it is given, as in Chrome, which paints it at that size.
        if (n == 0 && specified) contentW = Math.Max(contentW, avail);
        float boxW = contentW + frameL + frameR;
        if (s.MarginLeft.IsAuto && s.MarginRight.IsAuto) ml = Math.Max(0, (availW - boxW) / 2);
        else if (s.MarginLeft.IsAuto) ml = Math.Max(0, availW - boxW - mr);
        else if (table.Parent?.Style is { Rtl: true } && !s.Floated && !s.OutOfFlow) ml = Math.Max(0, availW - boxW - mr);
        else if (!s.Floated && !s.OutOfFlow) ml += LegacyBlockShift(table, availW - boxW - ml - mr);
        float bx = x + ml;

        var colX = new float[n + 1];
        float cxp = bx + frameL + hs;
        for (int c = 0; c < n; c++) { colX[c] = cxp; cxp += widths[c] + hs; }
        colX[n] = cxp;
        return (bx, boxW, frameT, frameB, frameH, colX, widths);
    }

    /// <summary>The widths of the columns that stay, out of those <see cref="TableModel.Uncollapsed"/> was given.</summary>
    private static float[] KeptColumns(TableModel m, float[] widths)
    {
        if (m.KeptColumns is not { } kept) return widths;
        var w = new float[kept.Length];
        for (int i = 0; i < kept.Length; i++) w[i] = widths[kept[i]];
        return w;
    }

    /// <summary>
    /// The collapsed outer borders of a table, whose halves are its frame: the widest resolved border along each edge, in
    /// the first row for the top, left and right and the last for the bottom, as Chrome lays them out (CSS 2.1 §17.6.2).
    /// </summary>
    private static (float Top, float Bottom, float Left, float Right) CollapsedOuterBorders(TableModel m, ComputedStyle s)
    {
        if (m.Rows.Count == 0) return (s.BorderTop, s.BorderBottom, s.BorderLeft, s.BorderRight);
        float t = 0, b = 0, l = 0, r = 0;
        foreach (var c in m.Rows[0].Cells)
        {
            t = Math.Max(t, c.CollapsedT);
            bool first = c.Col == 0, last = c.Col + c.ColSpan >= m.ColCount;
            // Right to left, the first column is on the right.
            if (m.Rtl ? last : first) l = Math.Max(l, c.CollapsedL);
            if (m.Rtl ? first : last) r = Math.Max(r, c.CollapsedR);
        }
        foreach (var c in m.Rows[^1].Ending) b = Math.Max(b, c.CollapsedB);
        return (t, b, l, r);
    }

    /// <summary>
    /// The border-box height a table is at least as tall as: its height, or the one aspect-ratio gives its width, limited
    /// by min-height and max-height; null when nothing sets one. Rows taller than that still make the table grow.
    /// </summary>
    private static float? TableHeight(ComputedStyle s, float boxW, float frameH, float frameV, float? cbH)
    {
        float extra = s.BorderBox ? 0 : frameV;
        float? h = null;
        if (HeightOf(s.Height, cbH) is float specified) h = specified + extra;
        else if (s.AspectRatio > 0)
        {
            // Chrome takes the table's content width for the width the ratio divides, whatever box-sizing says, and
            // applies the frame on top only when the ratio sizes the content box. This matches its output.
            float c = Math.Max(0, boxW - frameH);
            h = RatioOnBorderBox(s) ? c / s.AspectRatio : Math.Max(0, c - frameH) / s.AspectRatio + frameV;
        }
        if (h != null && HeightOf(s.MaxHeight, cbH) is float max) h = Math.Min(h.Value, max + extra);
        if (MinHeightOf(s, cbH) is float min && min > 0) h = Math.Max(h ?? 0, min + extra);
        return h;
    }

    /// <summary>
    /// When a table's height is more than its rows need, shares the difference out over the rows in proportion to their
    /// heights, as Chrome does (CSS 2.1 §17.5.3). Returns null when the rows already fill the table.
    /// </summary>
    private float[]? RowExtras(TableModel m, float available, float[] colX, float[] widths, float hs, float vs, bool collapse)
    {
        var heights = new float[m.Rows.Count];
        var measured = Capture(() =>
        {
            _measuringRows++;
            float top = 0;
            for (int r = 0; r < m.Rows.Count; r++)
            {
                float bottom = LayoutRow(m, r, top, colX, widths, hs, vs, collapse, allowMove: false);
                heights[r] = bottom - top;
                top = bottom + vs;
            }
            _measuringRows--;
            return top;
        });
        float extra = available - measured.Height;
        if (extra <= Eps) return null;
        float total = 0;
        foreach (var h in heights) total += h;
        var extras = new float[heights.Length];
        for (int r = 0; r < heights.Length; r++) extras[r] = total > Eps ? extra * heights[r] / total : extra / heights.Length;
        return extras;
    }

    /// <summary>
    /// The height of the footer rows that are repeated at the bottom of every page a table breaks across, as Chrome
    /// repeats them, or 0 when nothing is paginated or the footer is too tall to repeat usefully.
    /// </summary>
    private float FootReserve(TableModel m, float top, float[] colX, float[] widths, float hs, float vs, bool collapse)
    {
        if (!_paginate || _measuringRows > 0 || m.FootCount == 0 || m.Rows.Count <= m.HeadCount + m.FootCount) return 0;
        var foot = Capture(() =>
        {
            _measuringRows++;
            float y = 0;
            for (int r = m.Rows.Count - m.FootCount; r < m.Rows.Count; r++)
                y = LayoutRow(m, r, y, colX, widths, hs, vs, collapse, allowMove: false) + vs;
            _measuringRows--;
            return y;
        });
        return Repeats(foot.Height - vs, PageOf(top)) ? foot.Height : 0;
    }

    /// <summary>
    /// The room the header rows take where they are repeated at the top of a page, the border spacing under each row
    /// included.
    /// </summary>
    private float HeadRoom(TableModel m, float[] colX, float[] widths, float hs, float vs, bool collapse)
    {
        if (m.HeadCount == 0) return 0;
        var heads = Capture(() =>
        {
            _measuringRows++;
            float y = 0;
            for (int h = 0; h < m.HeadCount; h++)
                y = LayoutRow(m, h, y, colX, widths, hs, vs, collapse, allowMove: false) + vs;
            _measuringRows--;
            return y;
        });
        return heads.Height;
    }

    /// <summary>
    /// Whether a header or footer <paramref name="height"/> tall (its rows and the border spacing between them) is
    /// repeated on each page a table breaks across. As in Chrome, only one that takes at most a quarter of the page is:
    /// a taller one would leave too little room for the rows.
    /// </summary>
    private bool Repeats(float height, int page) => height <= _grid.Height(page) / 4 + Eps;

    /// <summary>
    /// Whether body rows <paramref name="r"/> and <paramref name="r"/> + 1 stay on one page: both are in a row group with
    /// break-inside: avoid, or break-after: avoid on the first or break-before: avoid on the second asks for it, as a
    /// report keeps a group together or a group's header row with its first detail row. The footer rows at the end of
    /// the table stay together too, as Chrome keeps them.
    /// </summary>
    private static bool KeepsWithNext(TableModel m, int r)
    {
        if (r >= m.Rows.Count - m.FootCount) return r + 1 < m.Rows.Count;
        if (r < m.HeadCount || r + 1 >= m.Rows.Count - m.FootCount) return false;
        RowModel a = m.Rows[r], b = m.Rows[r + 1];
        return a.Tr.Style.AvoidBreakAfter || b.Tr.Style.AvoidBreakBefore
               || a.Group != null && a.Group == b.Group && a.Group.Style.AvoidBreakInside;
    }

    /// <summary>
    /// Whether a body row starts a new page (a new column in multi-column layout) because of break-before on it or on
    /// the row group it starts, or break-after on the row or row group before it. As in Chrome, only breaks between
    /// body rows count: one before the first body row or after the last does not move the table or what follows it.
    /// </summary>
    private bool ForcedBreakBefore(TableModel m, int r)
    {
        if (!_paginate || r <= m.HeadCount || r >= m.Rows.Count - m.FootCount) return false;
        bool columns = _grid is ColumnGrid;
        RowModel row = m.Rows[r], prev = m.Rows[r - 1];
        bool startsGroup = prev.Group != row.Group;
        return Breaks(row.Tr.Style, before: true, columns) || Breaks(prev.Tr.Style, before: false, columns)
               || startsGroup && (row.Group?.Style is { } gs && Breaks(gs, before: true, columns)
                                  || prev.Group?.Style is { } ps && Breaks(ps, before: false, columns));

        static bool Breaks(ComputedStyle s, bool before, bool columns)
            => columns ? before ? s.ColumnBreakBefore : s.ColumnBreakAfter : before ? s.PageBreakBefore : s.PageBreakAfter;
    }

    /// <summary>Whether row <paramref name="r"/> is the first of rows that stay on one page (see <see cref="KeepsWithNext"/>).</summary>
    private bool StartsKeptRun(TableModel m, int r)
        => _paginate && _measuringRows == 0 && MayLayOutAgain && KeepsWithNext(m, r) && (r == 0 || !KeepsWithNext(m, r - 1));

    /// <summary>
    /// The height the rows kept on one page with row <paramref name="r"/> take below it, spacing included. Measuring stops
    /// once they are taller than a page: as in Chrome, such rows still start on a new page and then break where they must.
    /// </summary>
    private float KeptRunHeight(TableModel m, int r, float top, float[] colX, float[] widths, float hs, float vs, bool collapse)
    {
        float limit = _grid.Height(PageOf(top) + 1);
        var run = Capture(() =>
        {
            _measuringRows++;
            m.MeasuredFrom = r + 1;
            float y = 0;
            for (int k = r + 1; k < m.Rows.Count && KeepsWithNext(m, k - 1) && y <= limit; k++)
                y = LayoutRow(m, k, y + vs, colX, widths, hs, vs, collapse, allowMove: false);
            m.MeasuredFrom = 0;
            _measuringRows--;
            return y;
        });
        return run.Height;
    }

    /// <summary>
    /// Whether a page or column break falls in border spacing <paramref name="vs"/> tall that ends at <paramref name="y"/>:
    /// what comes before the spacing ends at or before the start of the page that <paramref name="y"/> is on.
    /// </summary>
    private bool BreakInSpacing(float y, float vs)
        => _paginate && vs > Eps && PageOf(y) > 0 && !AtPageTop(y) && y - vs < FlowStart(PageOf(y)) + 0.5f;

    /// <summary>Lays out one table row at <paramref name="rowTop"/> and returns its bottom. A row that would straddle a
    /// page boundary moves to the next page, where the table's header rows are repeated first; so does a row whose
    /// following rows, <paramref name="keepWith"/> tall, should stay on its page and do not fit there.</summary>
    private float LayoutRow(TableModel m, int r, float rowTop, float[] colX, float[] widths, float hs, float vs, bool collapse, bool allowMove,
        TableColumns[]? pageColumns = null, float keepWith = 0)
    {
        RoomForOps();
        var row = m.Rows[r];
        int n = m.ColCount;
        int rowStartOps = _ops.Count;
        float rowBottom = 0;
        GroupOp rowGroup = null!;
        // As in Chrome, a row that does not fit breaks inside, unless that would leave a cell's content all on the next
        // page; with a repeated header and footer that is only known once the row is laid out again around them.
        bool mayBreakInside = true;
        // As in Chrome, the border spacing above a row is dropped where a page or column break falls in it: the row
        // starts the next page, as a row moved there does, and the header is repeated above it.
        float spacingFrom = float.NaN;
        if (allowMove && r > 0 && BreakInSpacing(rowTop, vs))
        {
            spacingFrom = rowTop - vs;
            rowTop = FlowStart(PageOf(rowTop));
        }
        bool afterSpacingBreak = !float.IsNaN(spacingFrom);
        if (_measuringRows == 0 && m.SpanShared?[r] != true) ShareSpanHeights(m, r, colX, widths, hs, vs, collapse);
    layOut:
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (pageColumns != null) (colX, widths) = pageColumns[PageBox.Kind(PageOf(rowTop))];
            rowGroup = new GroupOp();
            _ops.Add(rowGroup);
            // As in Chrome, percentage heights in a cell whose height is definite (it has a fixed height, or the table
            // has one) resolve against the cell's final height, which is only known once the row is: the row is laid
            // out once to find it, with those percentages as auto, and then again. The first layout only measures.
            bool percent = _measuringRows == 0 && _tableDepth <= MaxMeasuredTableNesting && MayLayOutAgain && PercentCells(m, row);
            // The first layout of such a row is thrown away, so the probe stops here and the table is laid out in full.
            if (percent) _rowProbe = null;
            if (percent) _measuringRows++;
            SplitRowRoom? spanRoom = SpanRoom(m, r, rowTop, colX, widths, hs, vs, collapse);
            foreach (var cell in row.Cells)
            {
                var probe = _rowProbe;
                var outerRoom = _splitRow;
                if (cell.RowSpan > 1 && spanRoom != null) _splitRow = spanRoom;
                try
                {
                    LayoutCell(cell, rowTop, colX, widths, hs, collapse, m.Rtl, probe: probe);
                }
                finally
                {
                    _splitRow = outerRoom;
                }
                if (probe == null) continue;
                // Once the first content is placed, the probe has its answer. The cell's flow may have kept looking
                // while a chain in it could still move, but the cell is complete now. Past the chain's page, the table
                // stops, and so does the row, whose cells are not finished.
                if (!probe.Stopped && FirstContent(probe) is (_, var fy))
                {
                    probe.Stopped = PageOf(fy) > probe.KeepPage;
                    probe.Answered = !probe.Stopped && probe.StopsOnceAnswered;
                    _rowProbe = null;
                }
                if (probe.Done) return rowTop;
            }
            if (percent) _measuringRows--;
            float rowH = RowHeight(m, r, shareOfTable: true);
            if (percent)
            {
                Truncate(rowStartOps);
                rowGroup = new GroupOp();
                _ops.Add(rowGroup);
                foreach (var cell in row.Cells)
                {
                    var outerRoom = _splitRow;
                    if (cell.RowSpan > 1 && spanRoom != null) _splitRow = spanRoom;
                    try
                    {
                        LayoutCell(cell, rowTop, colX, widths, hs, collapse, m.Rtl, cell.RowSpan == 1 && IsDefiniteCell(m, cell) ? rowH : null);
                    }
                    finally
                    {
                        _splitRow = outerRoom;
                    }
                }
                // Content that the percentages made taller than the row (with margins, say) still makes it grow.
                rowH = Math.Max(rowH, RowHeight(m, r, shareOfTable: false));
            }
            rowBottom = rowTop + rowH;
            if (_splitRow != null)
            {
                // Content already went on past the room for the footer and header; the height the row was given goes
                // on past it too.
                float contentBottom = rowTop;
                foreach (var cell in row.Cells)
                    if (cell.RowSpan == 1) contentBottom = Math.Max(contentBottom, cell.Top + cell.ContentH);
                if (rowBottom > contentBottom + Eps) rowBottom = Math.Max(contentBottom, PastSplitRowRoom(rowTop, rowBottom));
            }
            foreach (var cell in row.Ending)
                if (cell.Row >= m.MeasuredFrom) rowBottom = Math.Max(rowBottom, cell.Top + cell.NeededH);

            // As in Chrome, the header goes on the table's first page whole: a header row that would break there, or that
            // starts on the next page with only the table's top edge and spacing before it, moves the whole table to the
            // next page instead (see LayoutTable). So does the first row of a table without a header that starts there.
            if (allowMove && attempt == 0 && m.MayMoveTable && MayLayOutAgain && (r < m.HeadCount || r == 0)
                && (PageOf(rowTop) > m.TopPage || r < m.HeadCount && CrossesPage(rowTop, rowBottom)))
            {
                _rowProbe = null;
                Truncate(rowStartOps);
                m.TableMove = Math.Max(0, rowBottom - FlowEnd(m.TopPage));
                return rowTop;
            }
            // A body row leaves room on its page for the footer repeated under it.
            float reserve = r >= m.HeadCount && r < m.Rows.Count - m.FootCount ? m.FootReserve : 0;
            float keptBottom = rowBottom + keepWith;
            bool forced = allowMove && attempt == 0 && !AtPageTop(rowTop) && ForcedBreakBefore(m, r);
            // As in Chrome, the footer rows at the end of the table do not break inside: they go to the next page whole
            // when they fit there, as a footer too tall to repeat does.
            bool footRow = r >= m.Rows.Count - m.FootCount;
            bool move = forced || allowMove && attempt == 0 && MayLayOutAgain && !AtPageTop(rowTop)
                        && (CrossesPage(rowTop, rowBottom + reserve) && rowBottom - rowTop <= _grid.Height(PageOf(rowTop) + 1)
                            && !(mayBreakInside && !footRow && BreaksInside(m, r, rowTop, reserve, collapse))
                            || keepWith > 0 && CrossesPage(rowTop, keptBottom + reserve));
            if (move && !CrossesPage(rowTop, rowBottom + reserve)) rowBottom = keptBottom;
            // A row that starts a page or column because the row before it ended right at the break, or the spacing
            // after it reached past the break, gets the header too; after the header itself, the whole table moves.
            bool atBreak = !move && allowMove && attempt == 0 && m.HeadCount > 0 && r >= m.HeadCount && PageOf(rowTop) > 0
                           && AtPageTop(rowTop) && (r > m.HeadCount || afterSpacingBreak || m.MayMoveTable);
            float spacingShortage = 0;
            if (afterSpacingBreak)
            {
                // The page before would have held the row if it had been this much taller.
                spacingShortage = spacingFrom + vs + (rowBottom - rowTop) + reserve - FlowEnd(PageOf(spacingFrom));
                if (attempt == 0) _columnNotes?.Break(PageOf(spacingFrom), spacingFrom, spacingShortage);
            }
            if (move || atBreak)
            {
                // A row without content moved: the headers repeated before it are content that may be dropped again,
                // so the table is laid out in full.
                _rowProbe = null;
                Truncate(rowStartOps);
                // The first row does not fit: the whole table moves (see LayoutTable), as in Chrome only when there is no
                // header or the header is repeated, so that it would not stay behind on its own and come again over the
                // row. A header too tall to repeat stays on this page.
                if (r == m.HeadCount && m.MayMoveTable
                    && (m.HeadCount == 0 || Repeats(HeadRoom(m, colX, widths, hs, vs, collapse) - vs, PageOf(rowTop) + (move ? 1 : 0))))
                {
                    m.TableMove = move ? rowBottom + reserve - FlowEnd(PageOf(rowTop))
                        : afterSpacingBreak ? spacingShortage : rowBottom - rowTop + reserve;
                    return rowTop;
                }
                TableBreak? pageBreak = null;
                if (move)
                {
                    _columnNotes?.Break(PageOf(rowTop), rowTop, rowBottom - FlowEnd(PageOf(rowTop)));
                    float bodyEnd = rowTop, end = rowTop, edgeHalf = 0;
                    if (reserve > 0)
                    {
                        // The footer closes the table on this page, where the row would have started. As in Chrome, it
                        // starts no lower than the page leaves room for it and the spacing under it: the spacing above
                        // it gives way first.
                        float footTop = Math.Max(rowTop - vs, Math.Min(rowTop, FlowEnd(PageOf(rowTop)) - reserve));
                        int footOps = _ops.Count;
                        var outerFoot = _repeatingFoot;
                        _repeatingFoot = m;
                        _rowAboveFoot = r - 1;
                        for (int f = m.Rows.Count - m.FootCount; f < m.Rows.Count; f++)
                            footTop = LayoutRow(m, f, footTop, colX, widths, hs, vs, collapse, allowMove: false, pageColumns) + vs;
                        _repeatingFoot = outerFoot;
                        // The structure has the footer once: its repeats are artifacts.
                        if (Tags != null) Untag(_ops, footOps);
                        end = footTop - vs;
                    }
                    else if (collapse && _measuringRows == 0) edgeHalf = PaintBreakEdge(m, r, rowTop, colX, widths);
                    rowTop = NextPage(rowTop);
                    if (collapse && _measuringRows == 0) pageBreak = new TableBreak(bodyEnd, end, edgeHalf, reserve > 0, rowTop, rowTop);
                }
                else if (!afterSpacingBreak) _columnNotes?.Exact(PageOf(rowTop), rowTop, rowBottom - rowTop, _grid);
                if (r >= m.HeadCount)
                {
                    float headStart = rowTop;
                    int headOps = _ops.Count;
                    for (int h = 0; h < m.HeadCount; h++)
                        rowTop = LayoutRow(m, h, rowTop, colX, widths, hs, vs, collapse, allowMove: false, pageColumns) + vs;
                    // The structure has the header once: its repeats are artifacts.
                    if (Tags != null) Untag(_ops, headOps);
                    if (!Repeats(rowTop - headStart - vs, PageOf(headStart)))
                    {
                        // Headers too tall to repeat: drop them again.
                        Truncate(rowStartOps);
                        rowTop = headStart;
                    }
                }
                if (pageBreak is { } pb) m.Breaks.Add(pb with { Resume = rowTop });
                continue;
            }
            break;
        }

        if (allowMove && RepeatsAroundSplit(m, r, rowTop, rowBottom))
        {
            Truncate(rowStartOps);
            // A row that could have moved whole breaks only where each of its cells keeps content on the first page.
            bool mayMove = mayBreakInside && !AtPageTop(rowTop) && rowBottom - rowTop <= _grid.Height(PageOf(rowTop) + 1)
                           && !SpanContentBelow(m, r, rowTop);
            float splitBottom = LayoutSplitRow(m, r, rowTop, rowBottom, colX, widths, hs, vs, collapse, pageColumns, mayMove);
            if (!float.IsNaN(splitBottom)) return splitBottom;
            mayBreakInside = false;
            goto layOut;
        }

        foreach (var cell in row.Ending)
        {
            if (cell.Row < m.MeasuredFrom) continue;
            if (cell.RowSpan > 1) LayOutSpanningCellAgain(m, cell, rowBottom, colX, widths, hs, collapse);
            FinishCell(m, cell, rowBottom, collapse);
        }

        // Under the cells, from the bottom up (CSS 2.1 §17.5.1): column groups, columns, the row group and the row.
        if (row.Cells.Count + row.Ending.Count > 0)
        {
            EarlierBorders? under = collapse ? BordersUnder(m, r, rowTop) : null;
            if (m.ColGroupBackground != null) PaintColumns(m, m.ColGroupBackground, r, rowGroup, rowTop, rowBottom, colX, widths, hs, under);
            if (m.ColBackground != null) PaintColumns(m, m.ColBackground, r, rowGroup, rowTop, rowBottom, colX, widths, hs, under);
            if (row.Group?.Style is { } gs && CssColor.IsVisible(gs.BackgroundColor))
                PaintRowBackground(m, r, gs.BackgroundColor, rowGroup, rowTop, rowBottom, colX, widths, hs, under);
            var rs = row.Tr.Style;
            if (CssColor.IsVisible(rs.BackgroundColor))
                PaintRowBackground(m, r, rs.BackgroundColor, rowGroup, rowTop, rowBottom, colX, widths, hs, under);
        }
        return rowBottom;
    }

    /// <summary>
    /// Shares the height that cells spanning rows down from row <paramref name="r"/> need beyond their rows out over
    /// those rows, in proportion to the rows' own heights (equally when they have none), as Chrome does before it breaks
    /// the table into pages. The rows the spans reach, and the spans starting among them, are measured once, without
    /// pages, when the first of them is laid out. A row that a span ends in still grows to the span's end where breaking
    /// the span across pages made it taller.
    /// </summary>
    private void ShareSpanHeights(TableModel m, int r, float[] colX, float[] widths, float hs, float vs, bool collapse)
    {
        int end = r;
        for (int k = r; k <= end && k < m.Rows.Count; k++)
            foreach (var cell in m.Rows[k].Cells)
                end = Math.Max(end, k + cell.RowSpan - 1);
        end = Math.Min(end, m.Rows.Count - 1);
        m.SpanShared ??= new bool[m.Rows.Count];
        for (int k = r; k <= end; k++) m.SpanShared[k] = true;
        if (end > r) ShareSpanHeights(m, r, end, colX, widths, hs, vs, collapse);
    }

    /// <summary>
    /// Shares the height out over rows <paramref name="r"/> to <paramref name="end"/>. It is a method of its own because
    /// measuring the rows captures its arguments, which would otherwise cost every row of every table an allocation.
    /// </summary>
    private void ShareSpanHeights(TableModel m, int r, int end, float[] colX, float[] widths, float hs, float vs, bool collapse)
    {
        int rows = m.Rows.Count;
        var heights = new float[end - r + 1];
        var spans = new List<(CellModel Cell, float Needed)>();
        var outerExtra = m.SpanExtra;
        m.SpanExtra = null;
        Capture(() =>
        {
            _measuringRows++;
            float top = 0;
            for (int k = r; k <= end; k++)
            {
                float bottom = LayoutRow(m, k, top, colX, widths, hs, vs, collapse, allowMove: false);
                heights[k - r] = RowHeight(m, k, shareOfTable: false);
                foreach (var cell in m.Rows[k].Cells)
                    if (cell.RowSpan > 1) spans.Add((cell, cell.NeededH));
                top = bottom + vs;
            }
            _measuringRows--;
            return top;
        });
        m.SpanExtra = outerExtra;

        // Shorter spans first, so that a longer span over them sees the rows as the shorter ones left them.
        spans.Sort(static (a, b) => a.Cell.RowSpan != b.Cell.RowSpan ? a.Cell.RowSpan.CompareTo(b.Cell.RowSpan) : a.Cell.Row.CompareTo(b.Cell.Row));
        var shared = (float[])heights.Clone();
        foreach (var (cell, needed) in spans)
        {
            int first = cell.Row - r, last = Math.Min(end, cell.Row + cell.RowSpan - 1) - r;
            float total = 0;
            for (int k = first; k <= last; k++) total += shared[k];
            float extra = needed - total - vs * (last - first);
            if (extra <= Eps) continue;
            int count = last - first + 1;
            for (int k = first; k <= last; k++) shared[k] += total > Eps ? extra * shared[k] / total : extra / count;
        }
        for (int k = r; k <= end; k++)
        {
            float add = shared[k - r] - heights[k - r];
            if (add <= Eps) continue;
            (m.SpanExtra ??= new float[rows])[k] = add;
        }
    }

    /// <summary>
    /// The room a cell spanning rows down from body row <paramref name="r"/> leaves on the pages it goes on to, or null when
    /// there is none to leave. Its rows are laid out one at a time and may break anywhere below it, and wherever they do,
    /// the table's header is repeated at the top of the next page and its footer at the bottom of each page, as over a row
    /// split across pages; so the spanning cell's content stops above that footer and goes on below that header.
    /// </summary>
    private SplitRowRoom? SpanRoom(TableModel m, int r, float rowTop, float[] colX, float[] widths, float hs, float vs, bool collapse)
    {
        if (!_paginate || _splitRow != null || _grid is ColumnGrid || r < m.HeadCount || r >= m.Rows.Count - m.FootCount) return null;
        if (m.HeadCount == 0 && m.FootReserve == 0) return null;
        bool spans = false;
        foreach (var cell in m.Rows[r].Cells) spans |= cell.RowSpan > 1;
        if (!spans) return null;
        int first = PageOf(rowTop);
        float head = HeadRoom(m, colX, widths, hs, vs, collapse);
        // Headers too tall to repeat are not repeated, as when a row moves to the next page.
        if (head > 0 && !Repeats(head - vs, first + 1)) head = 0;
        return head == 0 && m.FootReserve == 0 ? null : new SplitRowRoom(first, head, m.FootReserve);
    }

    /// <summary>
    /// Whether a cell spanning rows from above row <paramref name="r"/> down over it has content on the page the row
    /// starts on, below the row's top. Moving the row to the next page would leave that content outside the table there,
    /// over the footer repeated where the row would have started, so the row breaks inside instead, as the cell does.
    /// </summary>
    private bool SpanContentBelow(TableModel m, int r, float rowTop)
    {
        int page = PageOf(rowTop);
        for (int c = 0; c < m.ColCount; c++)
        {
            if (m.Grid[r, c] is not { } cell || cell.Row >= r || cell.Col != c) continue;
            for (int i = cell.OpsStart; i < cell.OpsEnd && i < _ops.Count; i++)
                if (LastContentBottom(_ops[i], page) > rowTop + Eps) return true;
        }
        return false;
    }

    /// <summary>The bottom of the lowest text line, image or drawing on <paramref name="page"/> among an op and the ops in it.</summary>
    private float LastContentBottom(DrawOp op, int page)
    {
        float bottom = float.NegativeInfinity;
        if (op is GroupOp g)
        {
            foreach (var o in g.Ops) bottom = Math.Max(bottom, LastContentBottom(o, page));
            return bottom;
        }
        if (FirstContentBox(op) is var (top, b) && PageOf(top) == page) bottom = b;
        return bottom;
    }

    /// <summary>
    /// Whether row <paramref name="r"/>, laid out at <paramref name="rowTop"/> across the end of its page, breaks there as
    /// Chrome breaks it rather than moving to the next page: its cells are broken one by one, so each cell the break goes
    /// through must have content before it, above the room the footer repeated there takes. A cell whose first line,
    /// image or drawing is past the break (with orphans, its first lines) would leave a break before its content, which
    /// Chrome avoids by moving the row. Rows kept whole by break-inside: avoid move; a cell spanning rows breaks with them.
    /// </summary>
    private bool BreaksInside(TableModel m, int r, float rowTop, float reserve, bool collapse)
    {
        var row = m.Rows[r];
        if (row.Tr.Style.AvoidBreakInside || row.Group?.Style.AvoidBreakInside == true) return false;
        int page = PageOf(rowTop);
        float limit = FlowEnd(page) - reserve;
        // A row that starts where the room for the footer does has nothing to leave before the break.
        if (rowTop >= limit - Eps) return false;
        // A cell spanning the row from above with content below the row's top keeps the row from moving: the row breaks
        // with it, even where its own cells have nothing before the break.
        if (SpanContentBelow(m, r, rowTop)) return true;
        foreach (var cell in row.Cells)
            if (!ContentBeforeBreak(cell, page, limit, collapse)) return false;
        return true;
    }

    /// <summary>
    /// Whether a cell may break at <paramref name="limit"/> on <paramref name="page"/>: as in Chrome, past the end of its
    /// own box only the height it was given or stretched to goes on, which breaks anywhere; its bottom padding and border
    /// do not break off its content; and content that goes on past the break needs some before it.
    /// </summary>
    private bool ContentBeforeBreak(CellModel cell, int page, float limit, bool collapse)
    {
        if (cell.Top + cell.ContentH <= limit + Eps) return true;
        var cs = cell.Td.Style;
        float below = cs.PaddingBottom.Resolve(cell.W) + (collapse ? cell.CollapsedB / 2 : cs.BorderBottom);
        if (cell.Top + cell.ContentH - below <= limit + Eps) return false;
        for (int i = cell.OpsStart; i < cell.OpsEnd && i < _ops.Count; i++)
            if (FirstContentBox(_ops[i]) is var (top, bottom)) return PageOf(top) == page && bottom <= limit + Eps;
        // A cell without content, only a height, breaks anywhere in that height, but as in Chrome not in its top border
        // and padding: with only those before the break, it goes to the next page with its row.
        float above = cs.PaddingTop.Resolve(cell.W) + (collapse ? cell.CollapsedT / 2 : cs.BorderTop);
        return cell.Top + above < limit - Eps;
    }

    /// <summary>The top and bottom of the first text line, image or drawing among an op and the ops in it.</summary>
    private static (float Top, float Bottom)? FirstContentBox(DrawOp op)
    {
        switch (op)
        {
            // The line box goes as far below the baseline as the baseline is below its top, give or take the descent.
            case TextOp t: return (t.LineTop, t.Baseline + (t.Baseline - t.LineTop) * 0.25f);
            case ImageOp im: return (im.Y, im.Y + im.H);
            case SvgOp sv: return (sv.Y, sv.Y + sv.H);
            case GroupOp g:
                foreach (var o in g.Ops)
                    if (FirstContentBox(o) is { } box) return box;
                return null;
            default: return null;
        }
    }

    /// <summary>
    /// Whether body row <paramref name="r"/>, laid out where it stays, is split across pages with a header or footer to
    /// repeat around it. Rows in columns and rows inside a split row keep their layout.
    /// </summary>
    private bool RepeatsAroundSplit(TableModel m, int r, float rowTop, float rowBottom)
    {
        if (!_paginate || _measuringRows > 0 || _splitRow != null || _grid is ColumnGrid || !MayLayOutAgain) return false;
        if (r < m.HeadCount || r >= m.Rows.Count - m.FootCount || m.HeadCount == 0 && m.FootReserve == 0) return false;
        // The room for the footer counts: a row that ends in it goes on past it.
        return CrossesPage(rowTop, rowBottom + m.FootReserve);
    }

    /// <summary>
    /// Lays out a body row split across pages as Chrome does: its content leaves room for the table's footer at the
    /// bottom of each page it goes on from and for the header at the top of each page it goes on to, where the header and
    /// footer are repeated, and its cells stop above the footer and go on below the header. Returns the row's bottom.
    /// </summary>
    private float LayoutSplitRow(TableModel m, int r, float rowTop, float firstBottom, float[] colX, float[] widths, float hs, float vs,
        bool collapse, TableColumns[]? pageColumns, bool mayMove)
    {
        int opsStart = _ops.Count;
        int first = PageOf(rowTop);
        float head = HeadRoom(m, colX, widths, hs, vs, collapse);
        // Headers too tall to repeat are not repeated, as when a row moves to the next page.
        if (head > 0 && !Repeats(head - vs, first + 1)) head = 0;
        float foot = m.FootReserve;

        // The pages the row may reach once it leaves that room: its breaks are known before its cells are painted, and
        // those it does not reach are dropped again.
        int breaksBefore = m.Breaks.Count;
        if (collapse)
        {
            // A split row only gets taller, so one whose unsplit bottom is past the page limit ends the layout there.
            CheckPageLimit(firstBottom - 0.5f);
            long pages = (long)PageOf(firstBottom - 0.5f) - first + 1;
            double reach = PageOf(firstBottom - 0.5f) + 1.0 + Math.Ceiling(pages * (head + foot) / Math.Max(1, _grid.MinHeight));
            // The pages past the limit are never reached either: without these two checks, a cell with a padding of 1e96px
            // added a break for each of millions of pages, and painted its borders once per break.
            int last = (int)Math.Min(reach, MaxPages + 1.0);
            for (int p = first; p < last; p++)
                m.Breaks.Add(SplitBreak(p, head, foot, vs));
        }

        float bottom;
        var outer = _splitRow;
        _splitRow = new SplitRowRoom(first, head, foot);
        try
        {
            bottom = LayoutRow(m, r, rowTop, colX, widths, hs, vs, collapse, allowMove: false, pageColumns);
        }
        finally
        {
            _splitRow = outer;
        }
        if (mayMove && !EveryCellStartsOn(m.Rows[r], first))
        {
            // The room for the footer pushed a cell's content to the next page: the row moves there whole instead.
            Truncate(opsStart);
            if (collapse) m.Breaks.RemoveRange(breaksBefore, m.Breaks.Count - breaksBefore);
            return float.NaN;
        }
        int lastPage = PageOf(bottom - 0.5f);
        if (collapse)
            for (int i = m.Breaks.Count - 1; i >= breaksBefore; i--)
                if (PageOf(m.Breaks[i].PageTop) > lastPage) m.Breaks.RemoveAt(i);

        for (int p = first; p < lastPage; p++)
        {
            var at = SplitBreak(p, head, foot, vs);
            if (foot > 0)
            {
                int footOps = _ops.Count;
                var outerFoot = _repeatingFoot;
                _repeatingFoot = m;
                _rowAboveFoot = r;
                float footTop = at.BodyEnd;
                for (int f = m.Rows.Count - m.FootCount; f < m.Rows.Count; f++)
                    footTop = LayoutRow(m, f, footTop, colX, widths, hs, vs, collapse, allowMove: false, pageColumns) + vs;
                _repeatingFoot = outerFoot;
                // The structure has the footer once: its repeats are artifacts.
                if (Tags != null) Untag(_ops, footOps);
            }
            if (head > 0)
            {
                int headOps = _ops.Count;
                float headTop = at.PageTop;
                for (int h = 0; h < m.HeadCount; h++)
                    headTop = LayoutRow(m, h, headTop, colX, widths, hs, vs, collapse, allowMove: false, pageColumns) + vs;
                if (Tags != null) Untag(_ops, headOps);
            }
        }
        return bottom;
    }

    /// <summary>Whether every cell of a row that has content has some of it on <paramref name="page"/>.</summary>
    private bool EveryCellStartsOn(RowModel row, int page)
    {
        foreach (var cell in row.Cells)
            for (int i = cell.OpsStart; i < cell.OpsEnd && i < _ops.Count; i++)
                if (FirstContentBox(_ops[i]) is var (top, _))
                {
                    if (PageOf(top) != page) return false;
                    break;
                }
        return true;
    }

    /// <summary>Where a table stops on page <paramref name="page"/> of a row split across pages, and goes on after it.</summary>
    private TableBreak SplitBreak(int page, float head, float foot, float vs)
    {
        float bodyEnd = _grid.Start(page + 1) - FootnoteReserve(page) - foot, top = _grid.Start(page + 1);
        return new TableBreak(bodyEnd, foot > 0 ? bodyEnd + foot - vs : bodyEnd, 0, foot > 0, top, top + head);
    }

    /// <summary>
    /// The background of a row or row group across the table. With collapsed borders it stops where the borders already
    /// drawn round the row end (see <see cref="BordersUnder"/>), cell by cell.
    /// </summary>
    private static void PaintRowBackground(TableModel m, int r, uint color, GroupOp into, float top, float bottom, float[] colX, float[] widths,
        float hs, EarlierBorders? earlier)
    {
        int n = m.ColCount;
        if (earlier is not { } under)
        {
            into.Ops.Add(new RectOp(colX[0], top, colX[n] - hs - colX[0], bottom - top, color));
            return;
        }
        // Collapsed borders leave no spacing between the columns, so the cells' spans and the gaps between them tile the
        // row from left to right; right to left, the first column is on the right. Neighbours with the same inset make one
        // band.
        float left = colX[0] + under.Left, right = colX[n] - hs - under.Right, b = bottom - under.Bottom;
        float runX = left, runInset = 0;
        // The row's cells whose top border was drawn before, which a row has in the order of their columns.
        var cells = m.Rows[r].Cells;
        int count = under.Tops ? cells.Count : 0;
        // Only where removing collapsed rows and columns left two overlapping cells in one column are the cells sorted
        // again, as they were when they were listed for each row: that sort keeps no order among equal columns, and
        // the bands must stay where they were.
        for (int i = 1; i < count; i++)
        {
            if (cells[i].Col != cells[i - 1].Col) continue;
            var sorted = new List<CellModel>();
            foreach (var cell in cells)
                if (TopInset(m, cell) > 0) sorted.Add(cell);
            sorted.Sort(static (x, y) => x.Col.CompareTo(y.Col));
            cells = sorted;
            count = sorted.Count;
            break;
        }
        for (int i = NextTop(0); i < count;)
        {
            var cell = cells[m.Rtl ? count - 1 - i : i];
            int col = cell.Col, span = cell.ColSpan;
            float inset = TopInset(m, cell);
            float x0 = m.Rtl ? ColumnX(m, col + span - 1, colX, widths, hs) : colX[col];
            float x1 = m.Rtl ? col > 0 ? ColumnX(m, col - 1, colX, widths, hs) : colX[n] - hs : col + span < n ? colX[col + span] : colX[n] - hs;
            Switch(Math.Max(x0, left), inset);
            i = NextTop(i + 1);
            if (i < count && cells[m.Rtl ? count - 1 - i : i] is var after && TopInset(m, after) == inset
                && (m.Rtl ? after.Col + after.ColSpan == col : after.Col == col + span)) continue;
            Switch(Math.Min(x1, right), 0);
        }
        if (right > runX) into.Ops.Add(new RectOp(runX, top + runInset, right - runX, b - top - runInset, color));

        // The first of the row's cells from the i-th on, counted from the left, that has such a border.
        int NextTop(int i)
        {
            while (i < count && !(TopInset(m, cells[m.Rtl ? count - 1 - i : i]) > 0)) i++;
            return i;
        }

        // Ends the band so far at x and starts one with another inset there.
        void Switch(float x, float inset)
        {
            if (inset == runInset) return;
            if (x > runX) into.Ops.Add(new RectOp(runX, top + runInset, x - runX, b - top - runInset, color));
            runX = Math.Max(runX, x);
            runInset = inset;
        }
    }

    /// <summary>
    /// The background of each column that has one, in row <paramref name="r"/> where a cell covers it. With collapsed
    /// borders it stops where the borders already drawn round the row end (see <see cref="BordersUnder"/>).
    /// </summary>
    private void PaintColumns(TableModel m, uint[] colors, int r, GroupOp into, float top, float bottom, float[] colX, float[] widths, float hs,
        EarlierBorders? earlier)
    {
        for (int c = 0; c < m.ColCount; c++)
        {
            if (!CssColor.IsVisible(colors[c]) || m.Grid[r, c] is not { } cell) continue;
            float x = ColumnX(m, c, colX, widths, hs), w = widths[c], t = top, b = bottom;
            if (earlier is { } under)
            {
                bool leftEdge = m.Rtl ? c == m.ColCount - 1 : c == 0, rightEdge = m.Rtl ? c == 0 : c == m.ColCount - 1;
                if (leftEdge) { x += under.Left; w -= under.Left; }
                if (rightEdge) w -= under.Right;
                if (cell.Row == r && !AtPageTop(top)) t += TopInset(m, cell);
                b -= under.Bottom;
            }
            into.Ops.Add(new RectOp(x, t, w, b - t, colors[c]));
        }
    }

    /// <summary>The left edge of column <paramref name="c"/>: right to left, the columns run from the right, as the cells do (see LayoutCell).</summary>
    private static float ColumnX(TableModel m, int c, float[] colX, float[] widths, float hs) =>
        m.Rtl ? colX[0] + colX[^1] - hs - colX[c] - widths[c] : colX[c];

    /// <summary>
    /// The height of row <paramref name="r"/> from its cells laid out last and its own height, and with
    /// <paramref name="shareOfTable"/> the part of the table's height it gets on top.
    /// </summary>
    private static float RowHeight(TableModel m, int r, bool shareOfTable)
    {
        var row = m.Rows[r];
        float rowH = 0;
        foreach (var cell in row.Cells)
            if (cell.RowSpan == 1) rowH = Math.Max(rowH, cell.NeededH);
        var trs = row.Tr.Style;
        if (!trs.Height.IsAuto && !trs.Height.IsPercent) rowH = Math.Max(rowH, trs.Height.Value);
        if (shareOfTable && m.SpanExtra != null) rowH += m.SpanExtra[r];
        if (shareOfTable && m.RowExtra != null) rowH = Math.Max(rowH, rowH + m.RowExtra[r]);
        return rowH;
    }

    /// <summary>
    /// Whether a cell of the row that spans only it is definite, its height fixed or the table's, and has children with
    /// percentage heights, which then resolve against the cell's height (a row's height alone does not make it definite).
    /// </summary>
    private static bool PercentCells(TableModel m, RowModel row)
    {
        foreach (var cell in row.Cells)
            if (cell.RowSpan == 1 && IsDefiniteCell(m, cell) && HasPercentHeightChild(cell.Td)) return true;
        return false;
    }

    private static bool IsDefiniteCell(TableModel m, CellModel cell) => m.DefiniteHeight || HeightOf(cell.Td.Style.Height, null) != null;

    /// <summary>
    /// Lays out a cell's content at <paramref name="rowTop"/>. <paramref name="rowHeight"/>, the height of the row once
    /// known, is given for a definite cell: the percentage heights of its content resolve against it.
    /// </summary>
    private void LayoutCell(CellModel cell, float rowTop, float[] colX, float[] widths, float hs, bool collapse, bool rtl, float? rowHeight = null,
        KeepProbe? probe = null)
    {
        _boxLayouts++;
        var td = cell.Td;
        var cs = td.Style;
        if (td.Id != null) SetAnchor(td.Id, rowTop);
        float w = (cell.ColSpan - 1) * hs;
        for (int c = cell.Col; c < cell.Col + cell.ColSpan; c++) w += widths[c];
        // Right to left, the columns run from the right: the cell's span is mirrored within the table.
        cell.X = rtl ? colX[0] + colX[^1] - hs - colX[cell.Col] - w : colX[cell.Col];
        cell.W = w;
        cell.Top = rowTop;

        float bl = collapse ? cell.CollapsedL / 2 : cs.BorderLeft, br = collapse ? cell.CollapsedR / 2 : cs.BorderRight;
        float bt = collapse ? cell.CollapsedT / 2 : cs.BorderTop, bb = collapse ? cell.CollapsedB / 2 : cs.BorderBottom;
        float pl = cs.PaddingLeft.Resolve(w), pr = cs.PaddingRight.Resolve(w), pt = cs.PaddingTop.Resolve(w), pb = cs.PaddingBottom.Resolve(w);

        cell.Group = new GroupOp();
        _ops.Add(cell.Group);
        cell.OpsStart = _ops.Count;
        float contentTop = rowTop + bt + pt;
        var outerFloats = EnterFormattingContext();
        var outerCb = _cbHeight;
        _cbHeight = rowHeight is float rh ? new CbHeights(Math.Max(0, rh - bt - pt - pb - bb)) : null;
        _flowProbe = probe;
        // A positioned cell is the containing block of its absolutely positioned descendants, as any positioned box is.
        cell.Frame = cs.Positioned || cs.Transform != null ? new CbFrame { Transformed = cs.Transform != null } : null;
        if (cell.Frame != null) _frames.Add(cell.Frame);
        float contentX = cell.X + bl + pl, contentW = Math.Max(0, w - bl - br - pl - pr), frameV = bt + pt + pb + bb;
        float? fitH = cs.ScaleToFit
            ? FitHeight(td, rowHeight is float rowH ? Math.Max(0, rowH - frameV) : null,
                HeightOf(cs.Height, null) is float cellH ? Math.Max(0, cellH - (cs.BorderBox ? frameV : 0)) : float.PositiveInfinity)
            : null;
        float contentBottom = fitH is float fit
            ? LayoutScaledToFit(td, contentX, contentTop, contentW, null, 0, fit)
            : LayoutFlow(td, contentX, contentTop, contentW);
        if (cell.Frame != null) _frames.Remove(cell.Frame);
        _cbHeight = outerCb;
        contentBottom = LeaveFormattingContext(outerFloats, contentBottom);
        cell.OpsEnd = _ops.Count;
        cell.NeededH = cell.ContentH = bt + pt + (contentBottom - contentTop) + pb + bb;
        if (!cs.Height.IsAuto && !cs.Height.IsPercent)
            cell.NeededH = Math.Max(cell.NeededH, cs.Height.Value + (cs.BorderBox ? 0 : bt + pt + pb + bb));
    }

    /// <summary>
    /// Lays out a definite cell that spans rows again once its last row ends, so that the percentage heights inside
    /// resolve against its height, as Chrome does; a cell of one row gets this from <see cref="LayoutRow"/>. The cell's
    /// ops sit among those of the rows after its first, so the new content takes the place of the old in one group. A
    /// cell broken across pages, or with footnote calls, which point at its ops, keeps its first layout.
    /// </summary>
    private void LayOutSpanningCellAgain(TableModel m, CellModel cell, float rowBottom, float[] colX, float[] widths, float hs, bool collapse)
    {
        int group = cell.OpsStart - 1, first = cell.OpsStart, end = cell.OpsEnd;
        if (_measuringRows > 0 || _tableDepth > MaxSpanRelayoutTableNesting || _spanRelayouts >= MaxSpanRelayoutNesting || !MayLayOutAgain || end <= first || end > _ops.Count
            || !ReferenceEquals(_ops[group], cell.Group) || CrossesPage(cell.Top, rowBottom)
            || !IsDefiniteCell(m, cell) || !HasPercentHeightChild(cell.Td))
            return;
        foreach (var call in _footnoteCalls)
            if (ReferenceEquals(call.Owner, _ops) && call.OpsIndex >= group) return;

        int start = _ops.Count;
        _spanRelayouts++;
        LayoutCell(cell, cell.Top, colX, widths, hs, collapse, m.Rtl, rowBottom - cell.Top);
        _spanRelayouts--;
        var content = new GroupOp();
        for (int i = cell.OpsStart; i < cell.OpsEnd; i++) content.Ops.Add(_ops[i]);
        _ops[group] = cell.Group!;
        _ops[first] = content;
        for (int i = first + 1; i < end; i++) _ops[i] = new GroupOp();
        _ops.RemoveRange(start, _ops.Count - start);
        cell.OpsStart = first;
        cell.OpsEnd = first + 1;
    }

    private void FinishCell(TableModel m, CellModel cell, float rowBottom, bool collapse)
    {
        var cs = cell.Td.Style;
        float h = rowBottom - cell.Top;
        // Boxes inside the cell drawn again on the later pages the cell is split across.
        if (_repeats != null) DrawCellRepeats(cell.Td, rowBottom - (collapse ? cell.CollapsedB / 2 : cs.BorderBottom) - cs.PaddingBottom.Resolve(cell.W));
        // As in Chrome, a cell that is split across pages or columns keeps its content at the top: aligned within the
        // whole cell, the content would start pages later, away from the heading that must stay with the table.
        float shift = CrossesPage(cell.Top, rowBottom) ? 0 : cs.VerticalAlign switch
        {
            // The content is aligned within the whole cell, also when the cell's height made it taller than the content.
            VerticalAlign.Middle => (h - cell.ContentH) / 2,
            VerticalAlign.Bottom or VerticalAlign.TextBottom => h - cell.ContentH,
            _ => 0,
        };
        if (shift > 0.01f)
            for (int i = cell.OpsStart; i < cell.OpsEnd && i < _ops.Count; i++) _ops[i].Offset(0, shift);

        if ((cs.ClipsX || cs.ClipsY) && cell.OpsEnd > cell.OpsStart && cell.OpsEnd <= _ops.Count) ClipCell(cell, h, collapse);
        if (cell.Frame is { Pending.Count: > 0 } frame) LayoutCellAbsolutes(cell, frame, h, shift, collapse);

        float x = cell.X, y = cell.Top, w = cell.W;
        if (cs.Anchor?.Names != null) NoteAnchor(cell.Td, cell.Group!.Ops, cell.Group, x, y, w, h);
        int sides = BoxPainter.AllSides;
        (float X, float Y, float W, float H)? backgroundArea = null;
        if (collapse)
        {
            sides = CollapsedSides(cell, AtPageTop(y));
            if (sides != BoxPainter.AllSides && (CssColor.IsVisible(cs.BackgroundColor) || cs.BackgroundImages != null))
                backgroundArea = CollapsedBackground(cell, h, sides);
            x -= cs.BorderLeft / 2;
            w += (cs.BorderLeft + cs.BorderRight) / 2;
            h += cs.BorderBottom / 2;
            // At the top of a page the outer half of the top border would land on the previous page.
            if (!AtPageTop(y))
            {
                y -= cs.BorderTop / 2;
                h += cs.BorderTop / 2;
            }
        }
        // empty-cells: hide leaves a cell without content bare, with separated borders only.
        if (cs.EmptyCellsHide && !collapse && IsEmptyCell(cell.Td)) return;
        if (collapse && CrossesBreak(m, cell.Top, rowBottom))
        {
            // On the pages the table stops on before the row ends, the cell stops with it, above the repeated footer,
            // and goes on under the repeated header.
            float clipTop = _grid.Start(PageOf(cell.Top));
            for (int i = 0; i <= m.Breaks.Count; i++)
            {
                float clipBottom = ClipOp.Far;
                if (i < m.Breaks.Count)
                {
                    if (m.Breaks[i].BodyEnd <= cell.Top + Eps || m.Breaks[i].BodyEnd >= rowBottom - Eps) continue;
                    clipBottom = m.Breaks[i].BodyEnd;
                }
                var part = new ClipOp(-ClipOp.Far, clipTop, 2 * ClipOp.Far, clipBottom - clipTop, null);
                BoxPainter.Paint(part, cs, x, y, w, h, _images, w, sides, collapsedCell: true, backgroundArea);
                PaintForeignEdges(m, cell, rowBottom, part);
                if (part.Ops.Count > 0) cell.Group!.Ops.Add(part);
                if (i < m.Breaks.Count) clipTop = m.Breaks[i].Resume;
            }
        }
        else
        {
            BoxPainter.Paint(cell.Group!, cs, x, y, w, h, _images, w, sides, collapsedCell: collapse, backgroundArea);
            if (collapse) PaintForeignEdges(m, cell, rowBottom);
        }
        if (collapse && _repeatingFoot == m && cell.Row == m.Rows.Count - m.FootCount && !AtPageTop(cell.Top)) PaintBorrowedTop(m, cell, _rowAboveFoot);
        if (collapse && cs.OutlineStyle != BorderStyle.None && cs.Visible)
        {
            // Collapsed borders are painted cell by cell, so the cells after this one would cover its outline. As in
            // Chrome, the outline goes over the table's content instead.
            int start = _ops.Count;
            var outline = new GroupOp();
            _ops.Add(outline);
            BoxPainter.PaintOutline(outline, cs, x, y, w, h, null);
            WrapLayer(start, LayerOp.OutlineOrder, stackingContext: false);
        }
    }

    /// <summary>
    /// Lays out the absolutely positioned boxes of a positioned cell against its padding box, after the content, and
    /// clips them as the cell clips its content.
    /// </summary>
    private void LayoutCellAbsolutes(CellModel cell, CbFrame frame, float h, float shift, bool collapse)
    {
        var cs = cell.Td.Style;
        float bl = collapse ? cell.CollapsedL / 2 : cs.BorderLeft, br = collapse ? cell.CollapsedR / 2 : cs.BorderRight;
        float bt = collapse ? cell.CollapsedT / 2 : cs.BorderTop, bb = collapse ? cell.CollapsedB / 2 : cs.BorderBottom;
        // Static positions move with the content that vertical-align moved.
        if (shift > 0.01f)
        {
            var pending = frame.TakePending()!;
            foreach (var (e, sx, sy) in pending) frame.Add(e, sx, sy + shift);
        }
        int start = _ops.Count;
        LayoutAbsolutes(frame, cell.X + bl, cell.Top + bt, Math.Max(0, cell.W - bl - br), Math.Max(0, h - bt - bb));
        if ((cs.ClipsX || cs.ClipsY) && _ops.Count > start)
        {
            float px = cell.X + bl, py = cell.Top + bt, pw = Math.Max(0, cell.W - bl - br), ph = Math.Max(0, h - bt - bb);
            if (!cs.ClipsX) { px -= ClipOp.Far; pw += 2 * ClipOp.Far; }
            if (!cs.ClipsY) { py -= ClipOp.Far; ph += 2 * ClipOp.Far; }
            var clip = new ClipOp(px, py, pw, ph, null);
            for (int i = start; i < _ops.Count; i++) clip.Ops.Add(_ops[i]);
            Truncate(start, keepFloats: true);
            _ops.Add(clip);
        }
    }

    /// <summary>A cell with nothing in it but white space, which empty-cells: hide does not paint.</summary>
    private static bool IsEmptyCell(Element td)
    {
        foreach (var c in td.Children)
        {
            if (c is TextNode t && string.IsNullOrWhiteSpace(t.Text)) continue;
            if (c is Element { Style.Display: Display.None }) continue;
            return false;
        }
        return true;
    }

    /// <summary>
    /// With collapsed borders, the part of a cell that its background may cover: it stops at the inner edge of each
    /// border that a neighbouring cell or the table draws. Those borders can be drawn before the cell, which would
    /// otherwise paint over them; in Chrome every background is under every collapsed border.
    /// </summary>
    private static (float X, float Y, float W, float H) CollapsedBackground(CellModel cell, float h, int sides)
    {
        var s = cell.Td.Style;
        float x0 = (sides & BoxPainter.Left) != 0 ? cell.X - s.BorderLeft / 2 : cell.X + cell.CollapsedL / 2;
        float x1 = (sides & BoxPainter.Right) != 0 ? cell.X + cell.W + s.BorderRight / 2 : cell.X + cell.W - cell.CollapsedR / 2;
        float y0 = (sides & BoxPainter.Top) != 0 ? cell.Top - s.BorderTop / 2 : cell.Top + cell.CollapsedT / 2;
        float y1 = (sides & BoxPainter.Bottom) != 0 ? cell.Top + h + s.BorderBottom / 2 : cell.Top + h - cell.CollapsedB / 2;
        return (x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// Moves a cell's content into a clip to its padding box (overflow other than visible). Later cells keep their op
    /// indices: the clip takes the place of the first op and empty groups stand in for the rest.
    /// </summary>
    private void ClipCell(CellModel cell, float h, bool collapse)
    {
        var cs = cell.Td.Style;
        float bl = collapse ? cell.CollapsedL / 2 : cs.BorderLeft, br = collapse ? cell.CollapsedR / 2 : cs.BorderRight;
        float bt = collapse ? cell.CollapsedT / 2 : cs.BorderTop, bb = collapse ? cell.CollapsedB / 2 : cs.BorderBottom;
        var (px, py, pw, ph, radii) = BoxPainter.OverflowClip(cs, cell.X, cell.Top, cell.W, h, bl, bt, br, bb,
            cs.PaddingLeft.Resolve(cell.W), cs.PaddingTop.Resolve(cell.W), cs.PaddingRight.Resolve(cell.W), cs.PaddingBottom.Resolve(cell.W),
            rounded: !collapse);
        if (!cs.ClipsX) { px -= ClipOp.Far; pw += 2 * ClipOp.Far; }
        if (!cs.ClipsY) { py -= ClipOp.Far; ph += 2 * ClipOp.Far; }
        var clip = new ClipOp(px, py, pw, ph, radii);
        for (int i = cell.OpsStart; i < cell.OpsEnd; i++)
        {
            clip.Ops.Add(_ops[i]);
            _ops[i] = new GroupOp();
        }
        _ops[cell.OpsStart] = clip;
    }

    // ------------------------------------------------------------------ intrinsic widths

    internal bool _measuring;

    // The widths of boxes with calc-size() before the calculation, which sizes the box itself; Intrinsic gives what the
    // box contributes to its container, after it.
    private Dictionary<Element, (float Min, float Max)>? _calcSizeBases;

    /// <summary>
    /// The min-content and max-content widths that size the box itself: <see cref="Intrinsic"/>, except for a box with
    /// a calc-size() width, whose calculation then applies to the size these give.
    /// </summary>
    private (float Min, float Max) OwnIntrinsic(Element e)
    {
        var result = Intrinsic(e);
        return e.Style.WidthCalcSize != null && _calcSizeBases != null && _calcSizeBases.TryGetValue(e, out var basis) ? basis : result;
    }

    /// <summary>Min-content and max-content border-box widths of a block-level element.</summary>
    internal (float Min, float Max) Intrinsic(Element e)
    {
        if (_intrinsicCache.TryGetValue(e, out var cached)) return cached;
        var s = e.Style;
        float frame = s.PaddingLeft.Resolve(0) + s.PaddingRight.Resolve(0) + s.BorderLeft + s.BorderRight;
        (float, float) result;
        if (OrthogonalTurn(e) is int turn and not 0)
        {
            result = OrthogonalIntrinsic(e, turn);
            _intrinsicCache[e] = result;
            return result;
        }
        if (e.IsReplaced)
        {
            bool saved = _measuring;
            _measuring = true;
            float w;
            if (e.IsPicture) ImageSize(e, 100000, out w, out _);
            else SvgSize(e, 100000, out w, out _);
            _measuring = saved;
            result = s.Width.IsPercent ? (0, w + frame) : (w + frame, w + frame);
        }
        else if (s.Display == Display.Table)
        {
            var m = GetTableModel(e);
            float hs = s.BorderCollapse ? 0 : s.BorderSpacingH;
            float mn = (m.ColCount > 0 ? (m.ColCount + 1) * hs : 0) + frame, mx = mn;
            for (int c = 0; c < m.ColCount; c++) mn += m.ColMin[c];
            result = (mn, Math.Max(mn, mx + ColumnsMaxWidth(m)));
        }
        else if (e.Name == "math")
        {
            // A formula is as wide as it is laid out, on one line.
            float w = MathWidth(e);
            result = (w + frame, w + frame);
        }
        else if (e.Control is { Kind: ControlKind.Text } && !s.FieldSizingContent)
        {
            // A text field is as wide as its size attribute (a textarea's cols) or its type says, whatever its value, as in Chrome;
            // with field-sizing: content it is measured by its value like any other box.
            float w = FormControls.FieldChars(e) is int chars ? FormControls.FieldWidthEm(chars) * s.FontSize
                : s.ControlWidth.Unit == LengthUnit.Pt ? s.ControlWidth.Value : FormControls.FieldWidthEm(20) * s.FontSize;
            result = (w + frame, w + frame);
        }
        else if (HasSizeContainment(s))
        {
            // Inline-size containment: the content does not count towards the box's min- and max-content widths.
            result = (frame, frame);
        }
        else
        {
            var (mn, mx) = ContentIntrinsic(e);
            result = (mn + frame, mx + frame);
        }
        if (!s.Width.IsAuto && !s.Width.IsPercent && !e.IsReplaced)
        {
            float w = s.Width.Value + (s.BorderBox ? 0 : frame);
            result = (Math.Max(w, s.Display == Display.Table ? result.Item1 : 0), Math.Max(w, s.Display == Display.Table ? result.Item1 : 0));
        }
        else if (s.WidthKeyword is SizeKeyword.MinContent or SizeKeyword.MaxContent && !e.IsReplaced)
        {
            // A box as wide as its min-content (or max-content) width contributes that width for both.
            float w = s.WidthKeyword == SizeKeyword.MinContent ? result.Item1 : result.Item2;
            result = (w, w);
        }
        if (s.WidthCalcSize is { } calcSize && s.Width.IsAuto && !e.IsReplaced)
        {
            // calc-size() changes the width the keyword gives, so it changes what the box contributes; a percentage
            // in it counts as zero here, as percentages of the containing block do in intrinsic sizes.
            (_calcSizeBases ??= new())[e] = result;
            result = (CalcSizedBorder(calcSize, result.Item1, frame, s.BorderBox, 0), CalcSizedBorder(calcSize, result.Item2, frame, s.BorderBox, 0));
        }
        else if (s.Width.IsAuto && s.AspectRatio > 0 && !e.IsReplaced)
        {
            float frameV = s.PaddingTop.Resolve(0) + s.PaddingBottom.Resolve(0) + s.BorderTop + s.BorderBottom;
            bool table = s.Display == Display.Table;
            if (ClampedHeight(s) is float h)
            {
                // aspect-ratio with a definite height: the width follows from the height. Content can only widen it while
                // min-width is auto and the overflow is visible (a table is never narrower than its columns).
                float w = RatioWidth(s, h, frame, frameV) + frame;
                float floor = table || s.MinWidth.IsAuto && !s.ClipsX ? result.Item1 : 0;
                result = (Math.Max(w, floor), Math.Max(w, floor));
            }
            else
            {
                // min-height and max-height carry over to the width through the ratio.
                var (tmin, tmax) = TransferredWidthLimits(s, frame, frameV);
                float mn = Math.Max(Math.Min(result.Item1, tmax + frame), tmin + frame);
                float mx = Math.Max(Math.Min(result.Item2, tmax + frame), tmin + frame);
                result = table ? (Math.Max(mn, result.Item1), Math.Max(mx, result.Item1)) : (mn, mx);
            }
        }
        if (!s.MaxWidth.IsAuto && !s.MaxWidth.IsPercent)
        {
            float mw = s.MaxWidth.Value + (s.BorderBox ? 0 : frame);
            result = (Math.Min(result.Item1, mw), Math.Min(result.Item2, mw));
        }
        if (e.Control is { Kind: ControlKind.Text or ControlKind.Combo or ControlKind.List } && s.Width.IsPercent)
        {
            // Text fields and selects with a percentage width are compressible (CSS Sizing 3 §5.2.2): as in Chrome, they
            // can shrink to their padding and borders, so they do not hold a table column or a shrink-to-fit box open.
            result = (Math.Min(result.Item1, frame), result.Item2);
        }
        if (!s.MinWidth.IsAuto && !s.MinWidth.IsPercent)
        {
            // A box is never narrower than its min-width, which wins over its max-width (CSS Sizing 3 §5.1), so its
            // min-content and max-content contributions are at least that wide too.
            float mw = s.MinWidth.Value + (s.BorderBox ? 0 : frame);
            result = (Math.Max(result.Item1, mw), Math.Max(result.Item2, mw));
        }
        _intrinsicCache[e] = result;
        return result;
    }

    /// <summary>Intrinsic widths of a run of inline content.</summary>
    private (float Min, float Max) RunIntrinsic(List<Node> nodes)
    {
        bool saved = _measuring;
        _measuring = true;
        _inline.EnterRun();
        try
        {
            var st = _inline.CollectInline(nodes, 100000);
            var result = ItemsIntrinsic(st.Items);
            _inline.ReturnState(st);
            return result;
        }
        finally
        {
            _inline.LeaveRun();
            _measuring = saved;
        }
    }

    /// <summary>
    /// The min-content and max-content widths of a run's items: the widest unbreakable group of words and the widest
    /// line between forced breaks.
    /// </summary>
    private static (float Min, float Max) ItemsIntrinsic(List<Item> items)
    {
        float min = 0, max = 0, group = 0, line = 0, trailing = 0;
        Item? prev = null;
        foreach (var it in items)
        {
            // The kerning between neighbouring words and spaces counts, as it does when the lines are broken.
            float kern = prev != null ? InlineLayout.PairKern(prev, it) : 0;
            prev = it;
            TrailingSpace(it, kern, ref trailing);
            if (it.Kind == ItemKind.Break)
            {
                min = Math.Max(min, group);
                max = Math.Max(max, line - trailing);
                group = line = trailing = 0;
                continue;
            }
            if (it.Kind == ItemKind.Space && it.Breakable)
            {
                min = Math.Max(min, group);
                group = 0;
                line += it.Width + kern;
                continue;
            }
            if (it.Kind == ItemKind.Float)
            {
                min = Math.Max(min, it.FloatMin);
                line += it.Width;
                continue;
            }
            line += it.Width + kern;
            if (it.Kind == ItemKind.Text && (it.Style.WordBreak == WordBreak.BreakAll || it.Style.OverflowWrap == OverflowWrap.Anywhere
                || it.Style.LineBreak == LineBreak.Anywhere))
            {
                // overflow-wrap: anywhere, word-break: break-all and line-break: anywhere let the word shrink down to
                // its widest letter.
                min = Math.Max(min, group);
                group = 0;
                var f = it.Style.Font;
                for (int k = 0; k < it.Length; k++) min = Math.Max(min, f.CharWidth(it.Source[it.Start + k], it.Style.TextSize) + it.Style.LetterSpacing);
                continue;
            }
            group += (it.MinWidth >= 0 ? it.MinWidth : it.Width) + (group > 0 ? kern : 0);
            if (it.BreakAfter != BreakAfter.None)
            {
                min = Math.Max(min, group + (it.BreakAfter == BreakAfter.SoftHyphen ? InlineLayout.HyphenWidth(it.Style) : 0));
                group = 0;
            }
        }
        return (Math.Max(min, group), Math.Max(max, line - trailing));
    }

    /// <summary>
    /// Keeps <paramref name="trailing"/> at the width of the collapsible spaces that end the line so far, which hang at
    /// the end of a line and so are left out of its max-content width, as in Chrome: "word " in a shrink-to-fit box is
    /// as wide as "word". Preserved spaces (pre-wrap) still count. An inline element's closing edge, even one with padding,
    /// and an anchor leave the spaces before them trailing.
    /// </summary>
    private static void TrailingSpace(Item it, float kern, ref float trailing)
    {
        switch (it.Kind)
        {
            case ItemKind.Space:
                trailing = InlineLayout.IsCollapsible(it.Style) ? trailing + it.Width + kern : 0;
                break;
            case ItemKind.Spacer:
            case ItemKind.Anchor:
            case ItemKind.Absolute:
            case ItemKind.Bidi:
            case ItemKind.Break:
                break;
            default:
                trailing = 0;
                break;
        }
    }

    /// <summary>Intrinsic widths of an element's content box.</summary>
    private (float Min, float Max) ContentIntrinsic(Element e)
    {
        var es = e.Style;
        if (es.IsFlex) return FlexIntrinsic(e);
        if (es.IsGrid) return GridIntrinsic(e);
        if (es.IsMultiColumn) return ColumnsIntrinsic(e);
        float min = 0, max = 0;
        List<Node>? run = null;
        bool saved = _measuring;
        _measuring = true;

        void FlushRun()
        {
            if (run == null || run.Count == 0) return;
            // The items come from the pool, which a paragraph laid out inside (an inline-block's) hands out again from
            // the start when it is done unless this run counts as open, and the words after the box then took the
            // place of the words before it.
            _inline.EnterRun();
            var st = _inline.CollectInline(run, 100000);
            run.Clear();
            var (runMin, runMax) = ItemsIntrinsic(st.Items);
            min = Math.Max(min, runMin);
            max = Math.Max(max, runMax);
            _inline.ReturnState(st);
            _inline.LeaveRun();
        }

        foreach (var child in e.Children)
        {
            if (child is TextNode) { (run ??= _inline.RentRun()).Add(child); continue; }
            var ce = (Element)child;
            if (ce.Style == null || ce.Style.Display == Display.None || ce.Detached) continue;
            if (ce.Style.OutOfFlow) continue;
            if (IsInlineLevel(ce) || ce.Style.Floated) { (run ??= _inline.RentRun()).Add(child); continue; }
            FlushRun();
            var (cmin, cmax) = Intrinsic(ce);
            var cs = ce.Style;
            float margins = (cs.MarginLeft.IsAuto || cs.MarginLeft.IsPercent ? 0 : cs.MarginLeft.Value)
                            + (cs.MarginRight.IsAuto || cs.MarginRight.IsPercent ? 0 : cs.MarginRight.Value);
            min = Math.Max(min, cmin + margins);
            max = Math.Max(max, cmax + margins);
        }
        FlushRun();
        _inline.ReturnRun(run);
        _measuring = saved;
        return (min, max);
    }
}
