using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Api.MemoryDB;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace GGXRuPatch;

/// <summary>
/// Walks MemoryDB.Instance tables every couple seconds and translates display text properties
/// in-place using RuStore.Master (supports both Official EN -> RU and JP -> RU).
/// </summary>
public class MasterTextRunner : MonoBehaviour
{
    const float Interval = 2f;

    public MasterTextRunner(IntPtr ptr) : base(ptr) { }

    float nextAt;
    int revision = -1;
    Table[] tables = Array.Empty<Table>();

    static readonly HashSet<string> SkipPropSubstrings = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id", "Asset", "Path", "Url", "Key", "Code", "Icon", "Image", "Voice", "Sound", "Bgm", "Prefab", "Tag", "Hash", "Version"
    };

    void Update()
    {
        if (Time.unscaledTime < nextAt) return;
        nextAt = Time.unscaledTime + Interval;
        var t0 = Diag.Start();
        try
        {
            Tick();
            Diag.End("MasterText.Tick", t0);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError(e);
            nextAt += 30f;
        }
    }

    void Tick()
    {
        var store = Plugin.Store;
        store.ReloadIfChanged();
        if (revision != store.Revision)
        {
            revision = store.Revision;
            tables = Table.DiscoverAll();
        }
        if (tables.Length == 0 || store.Master.Count == 0) return;
        var db = MemoryDB.Instance;
        if (db == null) return;

        int swapped = 0, walked = 0;
        foreach (var t in tables)
        {
            var n = t.Walk(db, store);
            if (n < 0) continue;
            walked++;
            swapped += n;
        }
        if (swapped > 0)
            Plugin.Logger.LogInfo($"MasterText: {swapped} strings translated across {walked} table(s).");
    }

    static bool IsSafeTextProperty(string name)
    {
        if (name.StartsWith("_", StringComparison.Ordinal)) return false;
        foreach (var bad in SkipPropSubstrings)
            if (name.EndsWith(bad, StringComparison.OrdinalIgnoreCase) || name.Equals(bad, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    sealed class NestedArrayProp
    {
        public PropertyInfo Prop;
        public PropertyInfo LengthProp;
        public MethodInfo GetItem;
        public PropertyInfo[] ChildStrProps;
    }

    sealed class Table
    {
        PropertyInfo onDb, count;
        MethodInfo item;
        PropertyInfo[] strProps;
        PropertyInfo[] arrProps;
        NestedArrayProp[] nestedProps;
        (IntPtr table, int count, IntPtr first, IntPtr last) seen;

        public static Table[] DiscoverAll()
        {
            var found = new List<Table>();
            foreach (var prop in typeof(MemoryDB).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.Name.StartsWith("_", StringComparison.Ordinal)) continue;
                var tt = prop.PropertyType;
                var entity = BaseMemoryTable(tt)?.GetGenericArguments()[0];
                if (entity == null) continue;

                var sProps = entity.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.PropertyType == typeof(string) && p.CanRead && p.CanWrite && IsSafeTextProperty(p.Name))
                    .ToArray();
                var aProps = entity.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.PropertyType == typeof(Il2CppStringArray) && p.CanRead && IsSafeTextProperty(p.Name))
                    .ToArray();

                // Also discover nested Il2CppReferenceArray<T> properties (e.g. SkillMaster.Descriptions!)
                var nList = new List<NestedArrayProp>();
                foreach (var p in entity.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!p.CanRead || p.Name.StartsWith("_", StringComparison.Ordinal)) continue;
                    var pt = p.PropertyType;
                    if (!pt.IsGenericType || !pt.Name.StartsWith("Il2CppReferenceArray", StringComparison.Ordinal)) continue;
                    var elemType = pt.GetGenericArguments()[0];
                    var childStrs = elemType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                        .Where(cp => cp.PropertyType == typeof(string) && cp.CanRead && cp.CanWrite && IsSafeTextProperty(cp.Name))
                        .ToArray();
                    if (childStrs.Length == 0) continue;
                    var lenP = pt.GetProperty("Length", BindingFlags.Public | BindingFlags.Instance);
                    var getI = pt.GetMethod("get_Item", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
                    if (lenP != null && getI != null)
                        nList.Add(new NestedArrayProp { Prop = p, LengthProp = lenP, GetItem = getI, ChildStrProps = childStrs });
                }

                if (sProps.Length == 0 && aProps.Length == 0 && nList.Count == 0) continue;

                var cnt = tt.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
                var itm = tt.GetMethod("get_Item", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
                if (cnt == null || itm == null) continue;

                found.Add(new Table { onDb = prop, count = cnt, item = itm, strProps = sProps, arrProps = aProps, nestedProps = nList.ToArray() });
            }
            return found.ToArray();
        }

        static Type BaseMemoryTable(Type type)
        {
            for (var t = type; t != null; t = t.BaseType)
                if (t.IsGenericType && t.Name.StartsWith("MemoryTable", StringComparison.Ordinal))
                    return t;
            return null;
        }

        public int Walk(MemoryDB db, RuStore store)
        {
            if (onDb.GetValue(db) is not Il2CppObjectBase tbl) return -1;
            var n = (int)count.GetValue(tbl);
            if (n == 0) return -1;
            var state = (tbl.Pointer, n, Pointer(tbl, 0), Pointer(tbl, n - 1));
            if (state == seen) return -1;
            seen = state;

            int swapped = 0;
            for (int i = 0; i < n; i++)
            {
                var obj = item.Invoke(tbl, new object[] { i });
                if (obj == null) continue;

                foreach (var p in strProps)
                {
                    var val = (string)p.GetValue(obj);
                    if (string.IsNullOrEmpty(val)) continue;
                    if (Lookup(store, val) is { } ru)
                    {
                        p.SetValue(obj, ru);
                        swapped++;
                    }
                }
                foreach (var p in arrProps)
                {
                    if (p.GetValue(obj) is not Il2CppStringArray arr) continue;
                    for (int k = 0; k < arr.Length; k++)
                    {
                        var val = arr[k];
                        if (string.IsNullOrEmpty(val)) continue;
                        if (Lookup(store, val) is { } ru)
                        {
                            arr[k] = ru;
                            swapped++;
                        }
                    }
                }
                foreach (var np in nestedProps)
                {
                    var subArr = np.Prop.GetValue(obj);
                    if (subArr == null) continue;
                    int subLen = (int)np.LengthProp.GetValue(subArr);
                    for (int k = 0; k < subLen; k++)
                    {
                        var child = np.GetItem.Invoke(subArr, new object[] { k });
                        if (child == null) continue;
                        foreach (var cp in np.ChildStrProps)
                        {
                            var val = (string)cp.GetValue(child);
                            if (string.IsNullOrEmpty(val)) continue;
                            if (Lookup(store, val) is { } ru)
                            {
                                cp.SetValue(child, ru);
                                swapped++;
                            }
                        }
                    }
                }
            }
            return swapped;
        }

        static string Lookup(RuStore store, string val)
        {
            if (store.Master.TryGetValue(val, out var ru) && ru != val) return ru;
            var norm = RuStore.Normalize(val);
            if (norm != val && store.Master.TryGetValue(norm, out ru) && ru != val) return ru;
            return null;
        }

        IntPtr Pointer(Il2CppObjectBase table, int index) =>
            item.Invoke(table, new object[] { index }) is Il2CppObjectBase o ? o.Pointer : IntPtr.Zero;
    }
}
