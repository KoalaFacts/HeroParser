using System.Buffers;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Reading.Data;

/// <summary>
/// Exposes a High-Throughput Tabular Binary (HTB) stream as a forward-only <see cref="DbDataReader"/>
/// suitable for bulk loading and streaming queries without reflection or NativeAOT metadata.
/// </summary>
public sealed partial class HtbDataReader : DbDataReader
{
    private readonly HtbStreamReader streamReader;
    private readonly HtbReadOptions options;
    private readonly HtbSchema? schemaOverride;
    private HtbSchema? schema;
    private Dictionary<string, int>? exactOrdinals;
    private Dictionary<string, int>? caseInsensitiveOrdinals;
    private RowCell[] currentCells = [];
    private byte[] maskBuffer = [];
    private bool headerInitialized;
    private bool hasRowsKnown;
    private bool hasRows;
    private bool hasPeekedRow;
    private bool hasCurrentRow;
    private bool isClosed;

    /// <summary>
    /// Initializes a new <see cref="HtbDataReader"/> over an HTB stream.
    /// </summary>
    /// <param name="stream">Readable stream containing HTB data.</param>
    /// <param name="options">Optional HTB read options; defaults to <see cref="HtbReadOptions.Default"/>.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, leaves <paramref name="stream"/> open when disposed.</param>
    public HtbDataReader(Stream stream, HtbReadOptions? options = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        this.options = options ?? HtbReadOptions.Default;
        this.options.Validate();
        streamReader = new HtbStreamReader(stream, this.options, leaveOpen);
    }

    internal HtbDataReader(Stream stream, HtbSchema? schemaOverride, HtbReadOptions? options = null, bool leaveOpen = false)
        : this(stream, options, leaveOpen)
    {
        this.schemaOverride = schemaOverride;
    }

    /// <inheritdoc />
    public override int FieldCount
    {
        get
        {
            EnsureNotClosed();
            EnsureHeaderInitialized();
            return schema!.Columns.Count;
        }
    }

    /// <inheritdoc />
    public override int Depth => 0;

    /// <inheritdoc />
    public override bool HasRows
    {
        get
        {
            EnsureNotClosed();
            EnsureHeaderInitialized();
            if (!hasRowsKnown)
            {
                if (TryReadNextRow())
                {
                    hasPeekedRow = true;
                    hasRows = true;
                }
                hasRowsKnown = true;
            }
            return hasRows;
        }
    }

    /// <inheritdoc />
    public override bool IsClosed => isClosed;

    /// <inheritdoc />
    public override int RecordsAffected => -1;

    /// <inheritdoc />
    public override object this[int ordinal] => GetValue(ordinal);

    /// <inheritdoc />
    public override object this[string name] => GetValue(GetOrdinal(name));

    /// <inheritdoc />
    public override bool Read()
    {
        EnsureNotClosed();
        if (!headerInitialized)
            EnsureHeaderInitialized();

        if (hasPeekedRow)
        {
            hasPeekedRow = false;
            hasCurrentRow = true;
            return true;
        }

        if (TryReadNextRow())
        {
            hasRows = true;
            hasRowsKnown = true;
            hasCurrentRow = true;
            return true;
        }

        hasRowsKnown = true;
        hasCurrentRow = false;
        Array.Clear(currentCells);
        return false;
    }

    /// <inheritdoc />
    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        EnsureNotClosed();
        cancellationToken.ThrowIfCancellationRequested();

        if (!headerInitialized)
            await EnsureHeaderInitializedAsync(cancellationToken).ConfigureAwait(false);

        if (hasPeekedRow)
        {
            hasPeekedRow = false;
            hasCurrentRow = true;
            return true;
        }

        if (await TryReadNextRowAsync(cancellationToken).ConfigureAwait(false))
        {
            hasRows = true;
            hasRowsKnown = true;
            hasCurrentRow = true;
            return true;
        }

        hasRowsKnown = true;
        hasCurrentRow = false;
        Array.Clear(currentCells);
        return false;
    }

    /// <inheritdoc />
    public override string GetName(int ordinal)
    {
        EnsureNotClosed();
        EnsureHeaderInitialized();
        ValidateOrdinal(ordinal);
        return schema!.Columns[ordinal].Name;
    }

    /// <inheritdoc />
    public override int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        EnsureNotClosed();
        EnsureHeaderInitialized();
        if (exactOrdinals is not null && exactOrdinals.TryGetValue(name, out int exact))
            return exact;
        if (caseInsensitiveOrdinals is not null && caseInsensitiveOrdinals.TryGetValue(name, out int ordinal))
            return ordinal;

        throw new IndexOutOfRangeException($"Column '{name}' does not exist.");
    }

    /// <inheritdoc />
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
    public override Type GetFieldType(int ordinal)
    {
        EnsureNotClosed();
        EnsureHeaderInitialized();
        ValidateOrdinal(ordinal);
        return MapClrType(schema!.Columns[ordinal].DataType);
    }

    /// <inheritdoc />
    public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

    /// <inheritdoc />
    public override object GetValue(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        return currentCells[ordinal].IsNull ? DBNull.Value : BoxCell(ordinal);
    }

    /// <inheritdoc />
    public override int GetValues(object[] values)
    {
        ThrowIfBeforeRead();
        ArgumentNullException.ThrowIfNull(values);
        int count = Math.Min(values.Length, schema!.Columns.Count);
        for (int i = 0; i < count; i++)
            values[i] = currentCells[i].IsNull ? DBNull.Value : BoxCell(i);
        return count;
    }

    /// <inheritdoc />
    public override bool IsDBNull(int ordinal)
    {
        ThrowIfBeforeRead();
        ValidateOrdinal(ordinal);
        return currentCells[ordinal].IsNull;
    }

    /// <inheritdoc />
    public override bool NextResult() => false;

    /// <inheritdoc />
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

    /// <inheritdoc />
    public override DataTable GetSchemaTable()
    {
        EnsureNotClosed();
        EnsureHeaderInitialized();

        var table = new DataTable("SchemaTable");
        table.Columns.Add(SchemaTableColumn.ColumnName, typeof(string));
        table.Columns.Add(SchemaTableColumn.ColumnOrdinal, typeof(int));
        table.Columns.Add(SchemaTableColumn.DataType, typeof(Type));
        table.Columns.Add(SchemaTableColumn.AllowDBNull, typeof(bool));

        for (int i = 0; i < schema!.Columns.Count; i++)
        {
            DataRow row = table.NewRow();
            row[SchemaTableColumn.ColumnName] = schema.Columns[i].Name;
            row[SchemaTableColumn.ColumnOrdinal] = i;
            row[SchemaTableColumn.DataType] = MapClrType(schema.Columns[i].DataType);
            row[SchemaTableColumn.AllowDBNull] = schema.Columns[i].IsNullable;
            table.Rows.Add(row);
        }

        return table;
    }

    /// <inheritdoc />
    public override void Close()
    {
        if (isClosed)
            return;

        isClosed = true;
        hasCurrentRow = false;
        hasPeekedRow = false;
        Array.Clear(currentCells);
        streamReader.Dispose();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Close();
        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (!isClosed)
        {
            isClosed = true;
            hasCurrentRow = false;
            hasPeekedRow = false;
            Array.Clear(currentCells);
            await streamReader.DisposeAsync().ConfigureAwait(false);
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

}
