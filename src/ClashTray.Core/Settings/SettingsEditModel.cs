using System.Globalization;
using ClashTray.Contracts;

namespace ClashTray.Core;

public enum SettingsNumberField { HttpPort, SocksPort, MixedPort, ControllerPort, SubscriptionRefreshHours }
public sealed record SettingsNumberInput(double Value, string Text, bool HasUncommittedText = false)
{
    public static SettingsNumberInput FromControl(double value, string text, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(culture);
        return new(value, text, !TryReadInteger(text, culture, out int parsed) || parsed != value);
    }

    internal static bool TryReadInteger(string text, CultureInfo culture, out int value)
    {
        value = 0;
        return text.Length <= 64 && int.TryParse(text, NumberStyles.Number, culture, out value);
    }
}
public sealed record SettingsNumberDraft(SettingsNumberInput Input, bool IsModified);
public sealed record SettingsEditValidationError(SettingsNumberField? Field, string? Detail);
public sealed record SettingsSaveCheckpoint(AppSettings Values, IReadOnlyDictionary<SettingsNumberField, SettingsNumberDraft> Numbers)
{
    internal bool TracksEdits { get; init; }
}

// Owns loaded baseline, draft, merge and validation. It has no UI, service or
// network dependencies. Draft values and raw NumberBox text remain distinct.
public sealed class SettingsEditModel
{
    private AppSettings? _baseline;
    private PendingSave? _pendingSave;
    private readonly Dictionary<SettingsNumberField, SettingsNumberDraft> _numbers = [];
    public bool IsLoaded => _baseline is not null;
    public AppSettings Values { get; private set; } = new();
    public IReadOnlyDictionary<SettingsNumberField, SettingsNumberDraft> Numbers => _numbers;
    public bool IsModified => !EditableDiff(_baseline ?? Values, Values).IsEmpty
        || _numbers.Values.Any(draft => draft.IsModified);

    public void Load(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _pendingSave = null;
        _baseline = settings;
        Values = settings;
        foreach (SettingsNumberField field in Enum.GetValues<SettingsNumberField>()) { _numbers[field] = Number(settings, field); }
    }

    public void Capture(AppSettings values, IReadOnlyDictionary<SettingsNumberField, SettingsNumberInput> numbers)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(numbers);
        if (_baseline is null) { throw new InvalidOperationException("Settings must be loaded before editing."); }
        AppSettings baseline = _baseline;
        if (_pendingSave is { } saving && Values != values)
        {
            saving.LaterEdits = EditableDiff(Values, values, saving.LaterEdits);
        }
        Values = EditableDiff(baseline, values).Apply(baseline);
        foreach (SettingsNumberField field in Enum.GetValues<SettingsNumberField>())
        {
            SettingsNumberInput input = numbers[field];
            if (_pendingSave is { } pending && !SameInput(_numbers[field].Input, input))
            {
                pending.LaterNumbers.Add(field);
            }
            _numbers[field] = new(input, DiffersFrom(input, baseline, field));
        }
    }

    public void MergeExternal(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_baseline is null) { Load(settings); return; }
        Values = _pendingSave is { } saving
            ? saving.LaterEdits.Apply(saving.Requested.Apply(settings))
            : EditableDiff(_baseline, Values).Apply(settings);
        _baseline = settings;
        foreach (SettingsNumberField field in Enum.GetValues<SettingsNumberField>())
        {
            SettingsNumberDraft current = _numbers[field];
            bool keep = _pendingSave is { } pending
                ? pending.LaterNumbers.Contains(field) || pending.Checkpoint.Numbers[field].IsModified : current.IsModified;
            _numbers[field] = keep ? new(current.Input, DiffersFrom(current.Input, settings, field)) : Number(settings, field);
        }
    }

    public bool TryCreatePatch(AppSettings latest, CultureInfo culture, out AppSettingsPatch patch, out SettingsEditValidationError? error)
    {
        ArgumentNullException.ThrowIfNull(latest);
        ArgumentNullException.ThrowIfNull(culture);
        AppSettingsPatch candidate = EditableDiff(_baseline ?? latest, Values, _pendingSave?.LaterEdits);
        foreach (SettingsNumberField field in Enum.GetValues<SettingsNumberField>())
        {
            SettingsNumberDraft draft = _numbers[field];
            SettingsNumberInput input = draft.Input;
            bool edited = draft.IsModified || _pendingSave?.LaterNumbers.Contains(field) == true;
            double number = edited ? input.Value : ReadNumber(latest, field);
            if (input.HasUncommittedText)
            {
                if (!SettingsNumberInput.TryReadInteger(input.Text, culture, out int typed))
                { return Invalid(field, out patch, out error); }
                number = typed;
            }
            int maximum = field == SettingsNumberField.SubscriptionRefreshHours ? 168 : 65535;
            if (!double.IsFinite(number) || number < 1 || number > maximum || number != Math.Truncate(number))
            { return Invalid(field, out patch, out error); }
            if (edited) { candidate = SetNumber(candidate, field, (int)number); }
        }
        patch = candidate;
        try { SettingsValidator.Validate(candidate.Apply(latest)); }
        catch (ArgumentException exception)
        {
            error = new SettingsEditValidationError(null, ErrorSanitizer.Sanitize(exception));
            return false;
        }
        error = null;
        return true;
    }

    public SettingsSaveCheckpoint CaptureSave()
    {
        AppSettings latest = _baseline ?? Values;
        AppSettingsPatch patch = EditableDiff(latest, Values);
        if (IsLoaded && TryCreatePatch(latest, CultureInfo.CurrentCulture, out AppSettingsPatch validated, out _))
        {
            patch = validated;
        }
        return CaptureSave(patch);
    }

    public SettingsSaveCheckpoint CaptureSave(AppSettingsPatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        SettingsSaveCheckpoint checkpoint = new(Values, new Dictionary<SettingsNumberField, SettingsNumberDraft>(_numbers)) { TracksEdits = true };
        _pendingSave = new(checkpoint, patch);
        return checkpoint;
    }

    public void AcceptSaved(AppSettings settings, SettingsSaveCheckpoint submitted) => FinishSave(settings, submitted, succeeded: true);

    public void RejectSave(AppSettings settings, SettingsSaveCheckpoint submitted) => FinishSave(settings, submitted, succeeded: false);

    private void FinishSave(AppSettings settings, SettingsSaveCheckpoint submitted, bool succeeded)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(submitted);
        if ((submitted.TracksEdits || _pendingSave is not null) && _pendingSave?.Checkpoint != submitted) { return; }
        AppSettingsPatch laterEdits = _pendingSave?.LaterEdits ?? EditableDiff(submitted.Values, Values);
        AppSettings desired = !succeeded && _pendingSave is { } failed ? failed.Requested.Apply(settings) : settings;
        Values = laterEdits.Apply(desired);
        foreach (SettingsNumberField field in Enum.GetValues<SettingsNumberField>())
        {
            SettingsNumberDraft draft = _numbers[field];
            SettingsNumberDraft original = submitted.Numbers[field];
            bool keep = (_pendingSave?.LaterNumbers.Contains(field) ?? draft != original)
                || (!succeeded && original.IsModified);
            _numbers[field] = keep && DiffersFrom(draft.Input, settings, field) ? new(draft.Input, true) : Number(settings, field);
        }
        _pendingSave = null;
        _baseline = settings;
    }

    private sealed class PendingSave(SettingsSaveCheckpoint checkpoint, AppSettingsPatch requested)
    {
        internal SettingsSaveCheckpoint Checkpoint { get; } = checkpoint;
        internal AppSettingsPatch Requested { get; } = requested;
        internal AppSettingsPatch LaterEdits { get; set; } = new();
        internal HashSet<SettingsNumberField> LaterNumbers { get; } = [];
    }

    private static bool SameInput(SettingsNumberInput left, SettingsNumberInput right) =>
        left.HasUncommittedText || right.HasUncommittedText ? left == right : left.Value.Equals(right.Value);

    private static bool DiffersFrom(SettingsNumberInput input, AppSettings settings, SettingsNumberField field) =>
        input.HasUncommittedText || input.Value != ReadNumber(settings, field);

    private static bool Invalid(SettingsNumberField field, out AppSettingsPatch patch, out SettingsEditValidationError? error)
    {
        patch = new AppSettingsPatch();
        error = new SettingsEditValidationError(field, null);
        return false;
    }
    private static SettingsNumberDraft Number(AppSettings settings, SettingsNumberField field)
    {
        int number = ReadNumber(settings, field);
        return new(new SettingsNumberInput(number, number.ToString(CultureInfo.CurrentCulture)), false);
    }
    private static int ReadNumber(AppSettings settings, SettingsNumberField field) => field switch
    {
        SettingsNumberField.HttpPort => settings.HttpPort,
        SettingsNumberField.SocksPort => settings.SocksPort,
        SettingsNumberField.MixedPort => settings.MixedPort,
        SettingsNumberField.ControllerPort => settings.ControllerPort,
        SettingsNumberField.SubscriptionRefreshHours => settings.SubscriptionRefreshHours,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };
    private static AppSettingsPatch SetNumber(AppSettingsPatch patch, SettingsNumberField field, int value) => field switch
    {
        SettingsNumberField.HttpPort => patch with { HttpPort = SettingPatchValue.Set(value) },
        SettingsNumberField.SocksPort => patch with { SocksPort = SettingPatchValue.Set(value) },
        SettingsNumberField.MixedPort => patch with { MixedPort = SettingPatchValue.Set(value) },
        SettingsNumberField.ControllerPort => patch with { ControllerPort = SettingPatchValue.Set(value) },
        SettingsNumberField.SubscriptionRefreshHours => patch with { SubscriptionRefreshHours = SettingPatchValue.Set(value) },
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };
    private static AppSettingsPatch EditableDiff(AppSettings baseline, AppSettings proposed, AppSettingsPatch? prior = null) =>
        (prior?.WithChanges(baseline, proposed) ?? AppSettingsPatch.Diff(baseline, proposed)) with
    {
        ActiveConfigurationId = default, SystemProxyEnabled = default, TunEnabled = default, NakhimovUnlocked = default,
        HttpPort = default, SocksPort = default, MixedPort = default, ControllerPort = default, SubscriptionRefreshHours = default
    };
}
