using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace HeroParser.Htbs.Records;

/// <summary>
/// A fast getter delegate for accessing property values.
/// </summary>
public delegate object? HtbGetter(object instance);

/// <summary>
/// A fast setter delegate for modifying property values.
/// </summary>
public delegate void HtbSetter(object instance, object? value);

/// <summary>
/// Provides fast, cached AOT-safe and expression-compiled property binders for HTB records.
/// </summary>
public sealed class HtbRecordBinder<T> : IHtbBinder<T> where T : new()
{
    private readonly HtbPropertyAccess<T>?[] columns;
    private readonly Action<T, Reading.HtbRecordReader<T>>?[] typedReads;
    private readonly Action<T, Writing.HtbStreamWriter>?[] typedWrites;

    /// <summary>
    /// Gets the schema associated with this binder.
    /// </summary>
    public HtbSchema Schema { get; }

    /// <summary>
    /// Initializes a new instance of <see cref="HtbRecordBinder{T}"/> using reflection.
    /// </summary>
    [RequiresUnreferencedCode("Dynamic record binding requires reflection and is not safe for Native AOT.")]
    public HtbRecordBinder(HtbSchema schema)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        columns = new HtbPropertyAccess<T>?[schema.Columns.Count];
        typedReads = new Action<T, Reading.HtbRecordReader<T>>?[schema.Columns.Count];
        typedWrites = new Action<T, Writing.HtbStreamWriter>?[schema.Columns.Count];

        for (int i = 0; i < schema.Columns.Count; i++)
        {
            var col = schema.Columns[i];
            if (col.Property == null)
                continue;

            var access = HtbPropertyAccess<T>.For(col.Property);
            columns[i] = access;
            HasValidation |= access.Validation != null;
        }
    }

    /// <summary>Whether any bound property has a <see cref="ValidateAttribute"/>.</summary>
    internal bool HasValidation { get; }

    internal HtbPropertyAccess<T>? GetColumn(int columnIndex) => columns[columnIndex];

    /// <summary>Prepares the delegates that read values without boxing them.</summary>
    internal void PrepareReading()
    {
        for (int i = 0; i < columns.Length; i++)
            typedReads[i] = columns[i]?.GetTypedRead(Schema.Columns[i].DataType);
    }

    /// <summary>Prepares the delegates that write values without boxing them.</summary>
    internal void PrepareWriting()
    {
        for (int i = 0; i < columns.Length; i++)
            typedWrites[i] = columns[i]?.GetTypedWrite(Schema.Columns[i].DataType);
    }

    internal Action<T, Writing.HtbStreamWriter>? GetTypedWrite(int columnIndex) => typedWrites[columnIndex];

    /// <summary>
    /// Checks if a column is bound.
    /// </summary>
    public bool IsColumnBound(int columnIndex)
    {
        return columnIndex >= 0 && columnIndex < columns.Length && columns[columnIndex] != null;
    }

    /// <summary>
    /// Binds a column value from the reader using dynamic reflection/expressions.
    /// </summary>
    public void BindField(T instance, int columnIndex, Reading.HtbRecordReader<T> reader, bool isNull)
    {
        if (isNull)
        {
            if (!Schema.Columns[columnIndex].IsNullable)
            {
                throw new HtbException(HtbErrorCode.CorruptData, $"Column '{Schema.Columns[columnIndex].Name}' is not nullable but null was read.");
            }
            SetValue(instance, columnIndex, null);
            return;
        }

        if (typedReads[columnIndex] is { } typedRead)
        {
            typedRead(instance, reader);
            return;
        }

        var dataType = Schema.Columns[columnIndex].DataType;
        object val = reader.ReadColumnValueInternal(dataType);
        SetValue(instance, columnIndex, val);
    }

    /// <summary>
    /// Binds a column value asynchronously from the reader using dynamic reflection/expressions.
    /// </summary>
    public async ValueTask BindFieldAsync(T instance, int columnIndex, Reading.HtbRecordReader<T> reader, bool isNull)
    {
        if (isNull)
        {
            if (!Schema.Columns[columnIndex].IsNullable)
            {
                throw new HtbException(HtbErrorCode.CorruptData, $"Column '{Schema.Columns[columnIndex].Name}' is not nullable but null was read.");
            }
            SetValue(instance, columnIndex, null);
            return;
        }

        var dataType = Schema.Columns[columnIndex].DataType;
        object val = await reader.ReadColumnValueInternalAsync(dataType);
        SetValue(instance, columnIndex, val);
    }

    /// <summary>
    /// Reads a struct into a box, whatever the columns are. <see cref="BindField"/> would only fill a copy of it.
    /// </summary>
    bool IHtbBinder<T>.TryReadRecord(Reading.HtbRecordReader<T> reader, ReadOnlySpan<byte> nullMask, [MaybeNullWhen(false)] out T record)
    {
        if (!typeof(T).IsValueType)
        {
            record = default;
            return false;
        }

        object boxed = new T();
        for (int i = 0; i < columns.Length; i++)
        {
            var column = Schema.Columns[i];
            bool isNull = (nullMask[i / 8] & (1 << (i % 8))) != 0;
            if (columns[i] is not { } access)
            {
                if (!isNull)
                    reader.SkipColumnValue(column.DataType);
                continue;
            }

            if (isNull && !column.IsNullable)
                throw new HtbException(HtbErrorCode.CorruptData, $"Column '{column.Name}' is not nullable but null was read.");
            access.SetValue(boxed, isNull ? null : reader.ReadColumnValueInternal(column.DataType));
        }

        record = (T)boxed;
        return true;
    }

    /// <summary>
    /// Extracts values from the record instance into an array matching the schema order.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public object? GetValue(T instance, int columnIndex)
    {
        return columns[columnIndex]!.GetValue(instance!);
    }

    /// <summary>
    /// Binds a value to the corresponding column index of the record instance.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetValue(T instance, int columnIndex, object? value)
    {
        columns[columnIndex]!.SetValue(instance!, value);
    }
}
