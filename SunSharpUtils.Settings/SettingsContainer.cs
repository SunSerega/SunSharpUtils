using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Threading;

using SunSharpUtils.Ext.Linq;
using SunSharpUtils.Threading;

namespace SunSharpUtils.Settings;

// On why tokens need to exist:
//
// They allow storing the default value and saver for each field in a static dictionary
// Attributes could do the same, but that would be junky
//
// They also allow comparing main and backup files without hacks like initializing 2 instances of GlobalSettings class
// Handling this without tokens would require loading at least the backup file into a dictionary first, to handle missing (default) and duplicate (overridden) keys

/// <summary>
/// Throws when user aborts loading settings when prompted to fix inconsistencies
/// </summary>
public sealed class SettingsLoadUserAbortedException() : Exception() { }

/// <summary>
/// </summary>
public abstract class SettingsContainer
{

    /// <summary>
    /// Contains delegates for handling different requests for user input
    /// <para/>
    /// Can set individual delegates or a new instace of <see cref="UserInterractionConfigState"/>, which requires all delegates to be set
    /// </summary>
    public static UserInterractionConfigState UserInterractionConfig { get; set; } = new()
    {
        AskIgnoreMalformedValue = q => Prompt.AskYesNo("Settings format issue", $"{q}\n\nIgnore?"),
        AskLoadBackupWhenNoOrg = q => Prompt.AskYesNo("Settings inconsistency", $"{q}\n\nSimply load backup?"),
        AskLoadOptions = (q, p_main, p_backup, p_abort) => Prompt.AskAny("Settings inconsistency", q, [p_main, p_backup, p_abort]),
    };
    /// <summary>
    /// </summary>
    public struct UserInterractionConfigState
    {
        /// <summary>
        /// Invoked when settings value cannot be parsed
        /// </summary>
        public required Func<String, Boolean> AskIgnoreMalformedValue { get; set; }
        /// <summary>
        /// Invoked when only settings backup file exists, by original is missing
        /// </summary>
        public required Func<String, Boolean> AskLoadBackupWhenNoOrg { get; set; }
        /// <summary>
        /// Invoked for each setting when it has different value in the original and backup files
        /// </summary>
        public required Func<String, String, String, String, String?> AskLoadOptions { get; set; }
    }

}

/// <summary>
/// Saves and loads settings of arbitrary structure to and from text files
/// Provides incremental saving and loading and maintains a backup file
/// </summary>
/// <typeparam name="TSelf"></typeparam>
/// <typeparam name="TData"></typeparam>
public abstract class SettingsContainer<TSelf, TData> : SettingsContainer
    where TSelf : SettingsContainer<TSelf, TData>
    where TData : struct
{
    private readonly String main_save_file_path;
    private readonly String back_save_file_path;
    private readonly Boolean save_all;
    private TData data;
    private Boolean is_shut_down = false;

    /// <summary>
    /// </summary>
    public String GetSettingsFile() => this.main_save_file_path;
    /// <summary>
    /// </summary>
    public String GetSettingsBackupFile() => this.back_save_file_path;
    /// <summary>
    /// </summary>
    public String GetSettingsDir() => Path.GetDirectoryName(this.main_save_file_path)!;

    /// <summary>
    /// Encoding used for settings files
    /// </summary>
    public static Encoding SettingsEncoding { get; set; } = new UTF8Encoding(true);

    /// <summary>
    /// Delay after the last setting change and the next full resave
    /// </summary>
    public static TimeSpan ResaveDelay { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>
    /// Delay after the first setting change and the urgent full resave
    /// </summary>
    public static TimeSpan ResaveMaxDelay { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Pretty name for error messages
    /// </summary>
    public static String ClassName => $"{typeof(TSelf)} = {nameof(SettingsContainer<,>)}<{typeof(TData)}>";

    private static readonly DelayedMultiUpdater<TSelf> delayed_resave = new(new()
    {
        Update = container => container.FullResave(),
        Description = $"{nameof(FullResave)} for {ClassName}",
        IsBackground = false
    });

    #region Init

    /// <summary>
    /// </summary>
    protected readonly ref struct FieldUpgradeContext(ref TData data, String? value)
    {
        private readonly ref TData data = ref data;

        /// <summary>
        /// Saved value or null if the value was set to default
        /// </summary>
        public String? Value { get; init; } = value;

        /// <summary>
        /// Overrides the value of given field
        /// </summary>
        /// <typeparam name="TField"></typeparam>
        /// <param name="token"></param>
        /// <param name="value"></param>
        public void Set<TField>(FieldToken<TField> token, TField value)
            where TField : IEquatable<TField>?
        {
            token.Set(ref this.data, value);
        }

    }
    /// <summary>
    /// </summary>
    protected delegate void FieldUpgradeAction(ref FieldUpgradeContext ctx);
    private static readonly Dictionary<String, FieldUpgradeAction> upgrade_actions = [];
    //TODO This cannot be called in static constructor of derived class, its run after the static constructor of SettingsContainer
    // - I should provide a way to register upgrade actions in a more reasonable way
    // - Tho this is a legacy system already, maybe I don't really need this
    /// <summary>
    /// When field token is not found, this action is called with the saved value or null if the last value was set to default
    /// </summary>
    protected static void RegisterUpgradeAct(String key, FieldUpgradeAction action) => upgrade_actions.Add(key, action);

    private static TData LoadData(String file_path, Boolean save_all, out Boolean need_resave)
    {
        var res = default_data;

        foreach (var token in field_tokens.Values)
            token.SetDefault(ref res);

        void HandleKey(String key, String? value, ref Boolean need_resave)
        {
            if (field_tokens.TryGetValue(key, out var token))
            {
                if (!token.IsDefault(ref res) || value is null)
                    need_resave = true;
                if (value is null)
                    token.SetDefault(ref res);
                else
                    token.Deserialize(ref res, value, ref need_resave);
            }
            else if (upgrade_actions.TryGetValue(key, out var action))
            {
                var ctx = new FieldUpgradeContext(ref res, value);
                action(ref ctx);
                need_resave = true;
            }
            else
                throw new FormatException($"Unknown settings field: {key}");
        }

        need_resave = false;
        var key_count = 0;
        foreach (var line in File.ReadLines(file_path))
            try
            {
                key_count++;
                var parts = line.Split('=', 2);
                if (parts.Length != 2)
                    throw new FormatException($"Settings line must have '=' separator");
                var key = parts[0];
                var value = parts[1];

                if (key.EndsWith('!'))
                {
                    if (value != "")
                        if (!UserInterractionConfig.AskIgnoreMalformedValue($"{file_path}\n\nIncremental deletion must have empty value:\n{line}"))
                            throw new SettingsLoadUserAbortedException();
                    HandleKey(key[..^1], value: null, ref need_resave);
                    continue;
                }

                HandleKey(key, value, ref need_resave);
            }
            catch (FormatException e)
            {
                if (!UserInterractionConfig.AskIgnoreMalformedValue($"{file_path}\n\nError parsing line:\n{line}\n\n{e.Message}"))
                    throw new SettingsLoadUserAbortedException();
            }
        if (save_all && key_count != field_tokens.Count)
            need_resave = true;

        return res;
    }

    private static TData default_data = default;
    private static Boolean tokens_initialized = false;
    private static void CheckTokenInitStatus()
    {
        if (tokens_initialized)
            return;

        if (typeof(TSelf).Attributes.HasFlag(TypeAttributes.BeforeFieldInit))
            throw new InvalidOperationException("Settings class must have a static constructor, to make sure static token fields are inited before instance constructor");

        if (typeof(TData).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Length != 0)
            throw new InvalidOperationException($"Settings data structure {typeof(TData)} must not have static fields");
        if (typeof(TData).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Length != 0)
            throw new InvalidOperationException($"Settings data structure {typeof(TData)} must only have public fields");

        var field_names = new HashSet<String>();
        foreach (var fi in typeof(TData).GetFields(BindingFlags.Instance | BindingFlags.Public))
            if (!field_names.Add(fi.Name))
                throw new InvalidOperationException($"Duplicate field name {fi.Name} in data structure {typeof(TData)}");

        if (!field_names.SetEquals(field_tokens.Keys))
        {
            var messages = new List<String>(3)
            {
                "SettingsContainer field mismatch",
            };

            var missing = field_names.Except(field_tokens.Keys);
            if (missing.Any())
                messages.Add($"Missing tokens: {missing.JoinToString(", ")}");

            var extra = field_tokens.Keys.Except(field_names);
            if (extra.Any())
                messages.Add($"Extra tokens: {extra.JoinToString(", ")}");

            throw new InvalidOperationException(messages.JoinToString(". "));
        }

        tokens_initialized = true;
    }

    /// <summary>
    /// Deploys settings for the specified path
    /// </summary>
    /// <param name="file_path_wo_ext">Full file path without extension for settings to store their data</param>
    /// <param name="save_all">If true, all fields will be saved, even if they have default value</param>
    /// <exception cref="SettingsLoadUserAbortedException"></exception>
    protected SettingsContainer(String file_path_wo_ext, Boolean save_all)
    {
        CheckTokenInitStatus();

        file_path_wo_ext = Path.GetFullPath(file_path_wo_ext);
        Directory.CreateDirectory(Path.GetDirectoryName(file_path_wo_ext)!);
        this.main_save_file_path = $"{file_path_wo_ext}.dat";
        this.back_save_file_path = $"{file_path_wo_ext}-Backup.dat";

        this.save_all = save_all;

        if (!File.Exists(this.main_save_file_path))
        {
            if (File.Exists(this.back_save_file_path))
            {
                if (!UserInterractionConfig.AskLoadBackupWhenNoOrg($"Backup file exists, but main settings file is missing:\n{file_path_wo_ext}"))
                    throw new SettingsLoadUserAbortedException();
                this.data = LoadData(this.back_save_file_path, save_all, out _);
                this.FullResave();
            }
            else
            {
                this.data = default_data;
                File.Create(this.main_save_file_path).Close();
                if (save_all && field_tokens.Count != 0)
                    this.FullResave();
            }
            return;
        }

        if (!File.Exists(this.back_save_file_path))
        {
            this.data = LoadData(this.main_save_file_path, save_all, out var need_resave);
            if (need_resave)
                this.FullResave();
            return;
        }

        var main_data = LoadData(this.main_save_file_path, save_all, out _);
        var back_data = LoadData(this.back_save_file_path, save_all, out _);

        foreach (var token in field_tokens.Values)
        {
            if (token.IsEqual(ref main_data, ref back_data))
                continue;

            var content_sb = new StringBuilder();
            content_sb.AppendLine($"Settings at [{file_path_wo_ext}] have mismatch of {token.Name} field between main and backup files");
            content_sb.AppendLine();
            content_sb.Append("Main file");
            if (token.IsDefault(ref main_data))
                content_sb.Append(" (default)");
            content_sb.AppendLine(":");
            content_sb.AppendLine(token.Serialize(ref main_data));
            content_sb.AppendLine();
            content_sb.Append("Backup file");
            if (token.IsDefault(ref back_data))
                content_sb.Append(" (default)");
            content_sb.AppendLine(":");
            content_sb.AppendLine(token.Serialize(ref back_data));

            const String P_Main = "Take main";
            const String P_Backup = "Take backup";
            const String P_Abort = "Abort";

            var choice = UserInterractionConfig.AskLoadOptions(content_sb.ToString(), P_Main, P_Backup, P_Abort);
            switch (choice)
            {
                case P_Main:
                    break;
                case P_Backup:
                    token.Copy(ref back_data, ref main_data);
                    break;
                case P_Abort or null:
                    throw new SettingsLoadUserAbortedException();
                default:
                    throw new NotImplementedException($"Invalid option: {choice}");
            }
        }

        this.data = main_data;
        this.FullResave();
    }

    #endregion

    #region FieldToken

    private static readonly Dictionary<String, FieldTokenBase> field_tokens = [];

    /// <summary>
    /// </summary>
    protected abstract class FieldTokenBase
    {
        /// <summary>
        /// </summary>
        public abstract String Name { get; }

        internal abstract Boolean IsDefault(ref TData data);
        internal abstract void SetDefault(ref TData res);

        internal abstract Boolean IsEqual(ref TData main_data, ref TData back_data);
        internal abstract void Copy(ref TData from, ref TData to);

        internal abstract String Serialize(ref TData res);
        internal abstract void Deserialize(ref TData res, String v, ref Boolean need_resave);

    }

    /// <summary>
    /// </summary>
    protected class FieldToken<TField> : FieldTokenBase
    {
        private static readonly EqualityComparer<TField> eq_comp = EqualityComparer<TField>.Default;

        private delegate TField DGetter(ref TData data);
        private delegate void DSetter(ref TData data, TField? value);

        private readonly String name;
        private readonly Boolean is_class_nullable;
        private readonly DGetter getter;
        private readonly DSetter setter;
        private readonly TField def_val;
        private readonly SettingsFieldSaver<TField> saver;

        /// <summary>
        /// </summary>
        public override String Name => this.name;

        /// <summary>
        /// </summary>
        public FieldToken(FieldInfo field, TField def_val, SettingsFieldSaver<TField> saver)
        {
            if (tokens_initialized)
                throw new InvalidOperationException("Field tokens must be defined before the first settings container is created");
            this.name = field.Name;
            this.is_class_nullable = new NullabilityInfoContext().Create(field).WriteState != NullabilityState.NotNull;
            if (this.name.EndsWith('!'))
                throw new ArgumentException("Field name must not end with '!', as it is reserved for incremental value deletion");
            {
                var param = Expression.Parameter(typeof(TData).MakeByRefType());
                var body = Expression.Field(param, field);
                var lambda = Expression.Lambda<DGetter>(body, param);
                this.getter = lambda.Compile();
            }
            {
                var param1 = Expression.Parameter(typeof(TData).MakeByRefType());
                var param2 = Expression.Parameter(typeof(TField));
                var body = Expression.Assign(Expression.Field(param1, field), param2);
                var lambda = Expression.Lambda<DSetter>(body, param1, param2);
                this.setter = lambda.Compile();
            }
            this.def_val = def_val;
            this.saver = saver;
            field_tokens.Add(this.name, this);
            this.setter(ref default_data, def_val);
        }

        /// <summary>
        /// </summary>
        public TField Get(ref TData data) => this.getter(ref data);
        /// <summary>
        /// </summary>
        /// <param name="data"></param>
        /// <param name="value"></param>
        /// <returns>true if value was updated</returns>
        public Boolean Set(ref TData data, TField value)
        {
            if (eq_comp.Equals(value, this.Get(ref data)))
                return false;
            if (!this.is_class_nullable && value is null)
                throw new InvalidOperationException($"Cannot set a non-nullable field {this.name} to null");
            this.setter(ref data, value);
            return true;
        }

        /// <summary>
        /// </summary>
        public TField Get(TSelf container) => this.Get(ref container.data);
        /// <summary>
        /// Sets the value and saves it to the settings file, if it has changed
        /// </summary>
        public void Set(TSelf container, TField value)
        {
            if (!this.Set(ref container.data, value))
                return;
            if (eq_comp.Equals(value, this.def_val))
                container.IncrementalDelete(this.name);
            else
                container.IncrementalSave(this.name, this.saver.Serialize(value));
            delayed_resave.Trigger(container, DelayedUpdateSpec.FromDelay(earliest_delay: ResaveDelay, urgent_delay: ResaveMaxDelay));
        }

        internal override Boolean IsDefault(ref TData data) => eq_comp.Equals(this.getter(ref data), this.def_val);
        internal override void SetDefault(ref TData res) => this.setter(ref res, this.def_val);

        internal override Boolean IsEqual(ref TData data1, ref TData data2) => eq_comp.Equals(this.getter(ref data1), this.getter(ref data2));
        internal override void Copy(ref TData from, ref TData to) => this.setter(ref to, this.getter(ref from));

        internal override String Serialize(ref TData res) => this.saver.Serialize(this.getter(ref res));
        internal override void Deserialize(ref TData res, String s, ref Boolean need_resave)
        {
            var v = this.saver.Deserialize(s);
            this.setter(ref res, v);
            var s2 = this.saver.Serialize(v);
            if (s != s2)
                need_resave = true;
        }

    }

    private static FieldToken<TField> MakeFieldTokenImpl<TField>(Expression<Func<TData, TField>> field_getter, TField def_val, SettingsFieldSaver<TField>? saver = null)
    {
        saver ??= SettingsFieldSaver<TField>.DefaultOrThrow;

        return new FieldToken<TField>(ExtractField(field_getter), def_val, saver);

        static FieldInfo ExtractField(Expression<Func<TData, TField>> field_getter)
        {
            if (field_getter.Parameters.Count != 1)
                ThrowFormat("Expression must have exactly one parameter");
            var param = field_getter.Parameters[0];

            if (field_getter.Body is not MemberExpression member_expr)
                ThrowFormat($"Body is not a member access, but {field_getter.Body.GetType()}");

            if (member_expr.Expression != param)
                ThrowFormat($"Member access is not on the parameter, but {member_expr.Expression}");

            if (member_expr.Member is not FieldInfo field)
                ThrowFormat($"Member is not a field, but {member_expr.Member.GetType()}");

            if (field.FieldType != typeof(TField))
                ThrowFormat($"Field is not of type {typeof(TField)}, but {field.FieldType}");

            return field;
            static void ThrowFormat(String explanation) => throw new ArgumentException($"Expression must be in the form data=>data.field: {explanation}");
        }
    }

    /// <summary>
    /// Defines a field token derived from a field getter expression
    /// </summary>
    /// <typeparam name="TField"></typeparam>
    /// <param name="field_getter"></param>
    /// <param name="def_val"></param>
    /// <param name="saver"></param>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException">If no saver is specified and no default is defined</exception>
    /// <exception cref="ArgumentException">If expression has the wrong format</exception>
    protected static FieldToken<TField> MakeFieldToken<TField>(Expression<Func<TData, TField>> field_getter, TField def_val, SettingsFieldSaver<TField>? saver = null)
        where TField : IEquatable<TField>? => MakeFieldTokenImpl(field_getter, def_val, saver);

    /// <summary>
    /// Defines a field token derived from a field getter expression
    /// </summary>
    /// <typeparam name="TField"></typeparam>
    /// <param name="field_getter"></param>
    /// <param name="def_val"></param>
    /// <param name="saver"></param>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException">If no saver is specified and no default is defined</exception>
    /// <exception cref="ArgumentException">If expression has the wrong format</exception>
    protected static FieldToken<TField?> MakeFieldToken<TField>(Expression<Func<TData, TField?>> field_getter, TField? def_val, SettingsFieldSaver<TField?>? saver = null)
        where TField : struct, IEquatable<TField> => MakeFieldTokenImpl(field_getter, def_val, saver);

    #endregion

    #region Save

    private readonly Lock disk_lock = new();

    private void ActOnDisk(Action act)
    {
        using var lock_scope = this.disk_lock.EnterScope();

        if (this.is_shut_down) return;

        if (!File.Exists(this.back_save_file_path))
            File.Copy(this.main_save_file_path, this.back_save_file_path);

        act();

        // Scope disposed
    }

    private void IncrementalSave(String name, String value) => this.ActOnDisk(() =>
    {
        File.AppendAllLines(this.main_save_file_path, [$"{name}={value}"], SettingsEncoding);
        File.AppendAllLines(this.back_save_file_path, [$"{name}={value}"], SettingsEncoding);
    });

    private void IncrementalDelete(String name) => this.ActOnDisk(() =>
    {
        File.AppendAllLines(this.main_save_file_path, [$"{name}!="], SettingsEncoding);
        File.AppendAllLines(this.back_save_file_path, [$"{name}!="], SettingsEncoding);
    });

    private void FullResave() => this.ActOnDisk(() =>
    {
        var sw = new StreamWriter(this.main_save_file_path, false, SettingsEncoding);

        foreach (var token in field_tokens.Values)
        {
            if (!this.save_all && token.IsDefault(ref this.data))
                continue;
            sw.WriteLine($"{token.Name}={token.Serialize(ref this.data)}");
        }

        sw.Close();
        File.Delete(this.back_save_file_path);
    });

    #endregion

    #region Shutdown

    /// <summary>
    /// Stops background resaves and deletes the settings files
    /// </summary>
    /// <exception cref="InvalidOperationException">If called more than once</exception>
    public void Shutdown()
    {
        using var lock_scope = this.disk_lock.EnterScope();
        if (this.is_shut_down)
            throw new InvalidOperationException($"{ClassName} stored at {this.main_save_file_path} is already shut down");
        this.is_shut_down = true;
        if (File.Exists(this.main_save_file_path))
            File.Delete(this.main_save_file_path);
        if (File.Exists(this.back_save_file_path))
            File.Delete(this.back_save_file_path);
    }

    /// <summary>
    /// </summary>
    ~SettingsContainer()
    {
        if (this.is_shut_down)
            return;

        Prompt.Notify("Settings not shut down", $"{ClassName}\n{this.main_save_file_path}\n\nMake sure to call .Shutdown() before deleting an object with settings");
        this.Shutdown();
    }

    #endregion

}