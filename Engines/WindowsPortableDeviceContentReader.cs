using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;

namespace ExpertNormCAD.Engines;

/// <summary>
/// Read-only WPD content-tree reader. It enumerates names, object types and sizes;
/// it does not transfer file payloads or modify the device.
/// </summary>
public static class WindowsPortableDeviceContentReader
{
    private static readonly Guid PortableDeviceClassId = new("728A21C5-3D9E-48D7-9810-864848F0F404");
    private static readonly Guid KeyCollectionClassId = new("DE2D022D-2480-43BE-97F0-D1FA2CF98F4F");
    private static readonly Guid FolderContentType = new("27E2E392-A111-48E0-AB0C-E17705A05F85");
    private static readonly WpdPropertyKey ObjectName = new(new Guid("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C"), 4);
    private static readonly WpdPropertyKey OriginalFileName = new(new Guid("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C"), 12);
    private static readonly WpdPropertyKey ContentType = new(new Guid("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C"), 7);
    private static readonly WpdPropertyKey ObjectSize = new(new Guid("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C"), 11);
    private const int MaximumObjects = 200000;
    private const int MaximumDepth = 96;
    private const string DeviceRootObjectId = "DEVICE";

    public static PortableDeviceContentInventory Read(PortableDeviceDescriptor device, CancellationToken token = default)
    {
        if (device == null) throw new ArgumentNullException(nameof(device));
        token.ThrowIfCancellationRequested();

        object? deviceObject = null;
        IPortableDevice? portableDevice = null;
        IPortableDeviceContent? content = null;
        IPortableDeviceProperties? properties = null;
        IPortableDeviceKeyCollection? keys = null;
        var result = new PortableDeviceContentInventory
        {
            DeviceName = device.FriendlyName,
            Manufacturer = device.Manufacturer,
            ReadStartedUtc = DateTime.UtcNow
        };

        try
        {
            var deviceType = Type.GetTypeFromCLSID(PortableDeviceClassId, throwOnError: true)
                ?? throw new InvalidOperationException("Windows Portable Device API недоступен.");
            deviceObject = Activator.CreateInstance(deviceType)
                ?? throw new InvalidOperationException("Не удалось создать WPD-сеанс.");
            portableDevice = (IPortableDevice)deviceObject;

            // Client information is optional in IPortableDevice::Open. No write-capable
            // interface or command is called anywhere in this reader.
            Marshal.ThrowExceptionForHR(portableDevice.Open(device.DeviceId, null));
            Marshal.ThrowExceptionForHR(portableDevice.Content(out content));
            Marshal.ThrowExceptionForHR(content.Properties(out properties));

            var keyType = Type.GetTypeFromCLSID(KeyCollectionClassId, throwOnError: true)
                ?? throw new InvalidOperationException("Не найден WPD KeyCollection.");
            object keyObject = Activator.CreateInstance(keyType)
                ?? throw new InvalidOperationException("Не удалось создать WPD KeyCollection.");
            keys = (IPortableDeviceKeyCollection)keyObject;
            Marshal.ThrowExceptionForHR(keys.Add(ref UnsafeKey(ObjectName)));
            Marshal.ThrowExceptionForHR(keys.Add(ref UnsafeKey(OriginalFileName)));
            Marshal.ThrowExceptionForHR(keys.Add(ref UnsafeKey(ContentType)));
            Marshal.ThrowExceptionForHR(keys.Add(ref UnsafeKey(ObjectSize)));

            var pending = new Stack<(string ObjectId, string ParentPath, int Depth)>();
            pending.Push((DeviceRootObjectId, string.Empty, 0));
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var parent = pending.Pop();
                if (parent.Depth > MaximumDepth)
                {
                    result.Warnings.Add($"Превышена допустимая глубина дерева: {parent.ParentPath}");
                    continue;
                }

                IEnumPortableDeviceObjectIDs? enumerator = null;
                try
                {
                    Marshal.ThrowExceptionForHR(content.EnumObjects(0, parent.ObjectId, IntPtr.Zero, out enumerator));
                    if (enumerator == null)
                        continue;

                    bool done = false;
                    while (!done)
                    {
                        token.ThrowIfCancellationRequested();
                        IntPtr objectIdArray = Marshal.AllocCoTaskMem(16 * IntPtr.Size);
                        var returnedPointers = new List<IntPtr>();
                        try
                        {
                            uint fetched = 0;
                            int hr = enumerator.Next(16, objectIdArray, out fetched);
                            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                            if (fetched > 16)
                                throw new InvalidOperationException("WPD вернул некорректное число объектов.");

                            for (int i = 0; i < fetched; i++)
                            {
                                IntPtr pointer = Marshal.ReadIntPtr(objectIdArray, i * IntPtr.Size);
                                if (pointer != IntPtr.Zero) returnedPointers.Add(pointer);
                            }

                            foreach (IntPtr pointer in returnedPointers)
                            {
                                token.ThrowIfCancellationRequested();
                                string objectId = Marshal.PtrToStringUni(pointer) ?? string.Empty;
                                if (string.IsNullOrWhiteSpace(objectId) || !visited.Add(objectId))
                                    continue;
                                if (result.Objects.Count >= MaximumObjects)
                                    throw new InvalidOperationException($"Превышен защитный предел {MaximumObjects:N0} объектов.");

                                var item = ReadObjectProperties(properties, keys, objectId);
                                item.ParentRelativePath = parent.ParentPath;
                                string component = SafeComponent(
                                    !string.IsNullOrWhiteSpace(item.OriginalFileName) && !item.IsFolder
                                        ? item.OriginalFileName
                                        : item.Name);
                                if (string.IsNullOrWhiteSpace(component))
                                    component = item.IsFolder ? "Folder" : "Object";
                                item.RelativePath = string.IsNullOrEmpty(parent.ParentPath)
                                    ? component
                                    : Path.Combine(parent.ParentPath, component);
                                result.Objects.Add(item);

                                if (item.IsFolder)
                                    pending.Push((objectId, item.RelativePath, parent.Depth + 1));
                            }

                            done = hr == 1 || fetched == 0; // S_FALSE means the final, partial batch.
                        }
                        finally
                        {
                            foreach (IntPtr pointer in returnedPointers)
                                Marshal.FreeCoTaskMem(pointer);
                            Marshal.FreeCoTaskMem(objectIdArray);
                        }
                    }
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"{parent.ParentPath}: {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    ReleaseCom(enumerator);
                }
            }

            result.ReadCompletedUtc = DateTime.UtcNow;
            return result;
        }
        finally
        {
            if (portableDevice != null)
            {
                try { portableDevice.Close(); } catch { }
            }
            ReleaseCom(keys);
            ReleaseCom(properties);
            ReleaseCom(content);
            ReleaseCom(portableDevice);
            if (deviceObject != null && Marshal.IsComObject(deviceObject) &&
                !ReferenceEquals(deviceObject, portableDevice))
                Marshal.ReleaseComObject(deviceObject);
        }
    }

    private static PortableDeviceObjectRecord ReadObjectProperties(
        IPortableDeviceProperties properties, IPortableDeviceKeyCollection keys, string objectId)
    {
        var record = new PortableDeviceObjectRecord { ObjectId = objectId };
        IPortableDeviceValues? values = null;
        try
        {
            Marshal.ThrowExceptionForHR(properties.GetValues(objectId, keys, out values));
            if (values == null)
                return record;

            record.Name = ReadString(values, ObjectName);
            record.OriginalFileName = ReadString(values, OriginalFileName);
            try
            {
                WpdPropertyKey key = ContentType;
                Marshal.ThrowExceptionForHR(values.GetGuidValue(ref key, out Guid type));
                record.ContentType = type;
                record.IsFolder = type == FolderContentType;
            }
            catch { }
            try
            {
                WpdPropertyKey key = ObjectSize;
                Marshal.ThrowExceptionForHR(values.GetUnsignedLargeIntegerValue(ref key, out ulong size));
                record.SizeBytes = size;
            }
            catch { }
        }
        catch (Exception ex)
        {
            record.MetadataError = ex.GetType().Name + ": " + ex.Message;
        }
        finally
        {
            ReleaseCom(values);
        }
        return record;
    }

    private static string ReadString(IPortableDeviceValues values, WpdPropertyKey propertyKey)
    {
        IntPtr value = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(values.GetStringValue(ref propertyKey, out value));
            return value == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(value) ?? string.Empty;
        }
        finally
        {
            if (value != IntPtr.Zero) Marshal.FreeCoTaskMem(value);
        }
    }

    private static string SafeComponent(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        foreach (char invalid in Path.GetInvalidFileNameChars())
            value = value.Replace(invalid, '_');
        value = value.Replace(Path.DirectorySeparatorChar, '_').Replace(Path.AltDirectorySeparatorChar, '_');
        return value.Trim().TrimEnd('.');
    }

    private static ref WpdPropertyKey UnsafeKey(WpdPropertyKey key)
    {
        // This helper returns a reference to a caller-local copy; the COM Add method
        // consumes the PROPERTYKEY synchronously and does not retain the pointer.
        return ref key;
    }

    private static void ReleaseCom(object? value)
    {
        if (value != null && Marshal.IsComObject(value))
            Marshal.ReleaseComObject(value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WpdPropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
        public WpdPropertyKey(Guid formatId, uint propertyId)
        {
            FormatId = formatId;
            PropertyId = propertyId;
        }
    }

    [ComImport, Guid("625E2DF8-6392-4CF0-9AD1-3CFA5F17775C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDevice
    {
        [PreserveSig] int Open([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IPortableDeviceValues? clientInfo);
        [PreserveSig] int SendCommand(uint flags, IPortableDeviceValues? parameters, out IPortableDeviceValues results);
        [PreserveSig] int Content(out IPortableDeviceContent content);
        [PreserveSig] int Capabilities(out IntPtr capabilities);
        [PreserveSig] int Cancel();
        [PreserveSig] int Close();
        [PreserveSig] int Advise(uint flags, IntPtr callback, IPortableDeviceValues? parameters, out IntPtr cookie);
        [PreserveSig] int Unadvise([MarshalAs(UnmanagedType.LPWStr)] string cookie);
        [PreserveSig] int GetPnPDeviceID(out IntPtr deviceId);
    }

    [ComImport, Guid("6A96ED84-7C73-4480-9938-BF5AF477D426"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceContent
    {
        [PreserveSig] int EnumObjects(uint flags, [MarshalAs(UnmanagedType.LPWStr)] string parentObjectId,
            IntPtr filter, out IEnumPortableDeviceObjectIDs enumerator);
        [PreserveSig] int Properties(out IPortableDeviceProperties properties);
        [PreserveSig] int Transfer(out IntPtr resources);
        [PreserveSig] int CreateObjectWithPropertiesOnly(IntPtr values, out IntPtr objectId);
        [PreserveSig] int CreateObjectWithPropertiesAndData(IntPtr values, out IStream stream,
            ref uint optimalBufferSize, out IntPtr cookie);
        [PreserveSig] int Delete(uint options, IntPtr objectIds, out IntPtr results);
        [PreserveSig] int GetObjectIDsFromPersistentUniqueIDs(IntPtr persistentUniqueIds, out IntPtr objectIds);
        [PreserveSig] int Cancel();
        [PreserveSig] int Move(IntPtr objectIds, [MarshalAs(UnmanagedType.LPWStr)] string destinationFolderObjectId, out IntPtr results);
        [PreserveSig] int Copy(IntPtr objectIds, [MarshalAs(UnmanagedType.LPWStr)] string destinationFolderObjectId, out IntPtr results);
    }

    [ComImport, Guid("10ECE955-CF41-4728-BFA0-41EEDF1BBF19"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumPortableDeviceObjectIDs
    {
        [PreserveSig] int Next(uint count, IntPtr objectIds, out uint fetched);
        [PreserveSig] int Skip(uint count);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumPortableDeviceObjectIDs clone);
        [PreserveSig] int Cancel();
    }

    [ComImport, Guid("7F6D695C-03DF-4439-A809-59266BEEE3A6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceProperties
    {
        [PreserveSig] int GetSupportedProperties([MarshalAs(UnmanagedType.LPWStr)] string objectId, out IntPtr keys);
        [PreserveSig] int GetPropertyAttributes([MarshalAs(UnmanagedType.LPWStr)] string objectId, ref WpdPropertyKey key, out IPortableDeviceValues attributes);
        [PreserveSig] int GetValues([MarshalAs(UnmanagedType.LPWStr)] string objectId, IPortableDeviceKeyCollection keys, out IPortableDeviceValues values);
        [PreserveSig] int SetValues([MarshalAs(UnmanagedType.LPWStr)] string objectId, IPortableDeviceValues values, out IPortableDeviceValues results);
        [PreserveSig] int Delete([MarshalAs(UnmanagedType.LPWStr)] string objectId, IPortableDeviceKeyCollection keys);
        [PreserveSig] int Cancel();
    }

    [ComImport, Guid("DADA2357-E0AD-492E-98DB-DD61C53BA353"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceKeyCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out WpdPropertyKey key);
        [PreserveSig] int Add(ref WpdPropertyKey key);
        [PreserveSig] int Clear();
        [PreserveSig] int RemoveAt(uint index);
    }

    [ComImport, Guid("6848F6F2-3155-4F86-B6F5-263EEEAB3143"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceValues
    {
        [PreserveSig] int GetCount(IntPtr count);
        [PreserveSig] int GetAt(uint index, IntPtr key, IntPtr value);
        [PreserveSig] int SetValue(IntPtr key, IntPtr value);
        [PreserveSig] int GetValue(IntPtr key, IntPtr value);
        [PreserveSig] int SetStringValue(IntPtr key, IntPtr value);
        [PreserveSig] int GetStringValue(ref WpdPropertyKey key, out IntPtr value);
        [PreserveSig] int SetUnsignedIntegerValue(IntPtr key, uint value);
        [PreserveSig] int GetUnsignedIntegerValue(IntPtr key, out uint value);
        [PreserveSig] int SetSignedIntegerValue(IntPtr key, int value);
        [PreserveSig] int GetSignedIntegerValue(IntPtr key, out int value);
        [PreserveSig] int SetUnsignedLargeIntegerValue(IntPtr key, ulong value);
        [PreserveSig] int GetUnsignedLargeIntegerValue(ref WpdPropertyKey key, out ulong value);
        [PreserveSig] int SetSignedLargeIntegerValue(IntPtr key, long value);
        [PreserveSig] int GetSignedLargeIntegerValue(IntPtr key, out long value);
        [PreserveSig] int SetFloatValue(IntPtr key, float value);
        [PreserveSig] int GetFloatValue(IntPtr key, out float value);
        [PreserveSig] int SetErrorValue(IntPtr key, int value);
        [PreserveSig] int GetErrorValue(IntPtr key, out int value);
        [PreserveSig] int SetKeyValue(IntPtr key, IntPtr value);
        [PreserveSig] int GetKeyValue(IntPtr key, IntPtr value);
        [PreserveSig] int SetBoolValue(IntPtr key, int value);
        [PreserveSig] int GetBoolValue(IntPtr key, out int value);
        [PreserveSig] int SetIUnknownValue(IntPtr key, IntPtr value);
        [PreserveSig] int GetIUnknownValue(IntPtr key, out IntPtr value);
        [PreserveSig] int SetGuidValue(IntPtr key, ref Guid value);
        [PreserveSig] int GetGuidValue(ref WpdPropertyKey key, out Guid value);
        [PreserveSig] int SetBufferValue(IntPtr key, IntPtr value, uint size);
        [PreserveSig] int GetBufferValue(IntPtr key, out IntPtr value, out uint size);
        [PreserveSig] int SetIPortableDeviceValuesValue(IntPtr key, IPortableDeviceValues value);
        [PreserveSig] int GetIPortableDeviceValuesValue(IntPtr key, out IPortableDeviceValues value);
        [PreserveSig] int SetIPortableDevicePropVariantCollectionValue(IntPtr key, IntPtr value);
        [PreserveSig] int GetIPortableDevicePropVariantCollectionValue(IntPtr key, out IntPtr value);
        [PreserveSig] int SetIPortableDeviceKeyCollectionValue(IntPtr key, IPortableDeviceKeyCollection value);
        [PreserveSig] int GetIPortableDeviceKeyCollectionValue(IntPtr key, out IPortableDeviceKeyCollection value);
        [PreserveSig] int SetIPortableDeviceValuesCollectionValue(IntPtr key, IntPtr value);
        [PreserveSig] int GetIPortableDeviceValuesCollectionValue(IntPtr key, out IntPtr value);
        [PreserveSig] int RemoveValue(IntPtr key);
        [PreserveSig] int CopyValuesFromPropertyStore(IntPtr store);
        [PreserveSig] int CopyValuesToPropertyStore(IntPtr store);
        [PreserveSig] int Clear();
    }
}

public sealed class PortableDeviceContentInventory
{
    public string DeviceName { get; set; } = string.Empty;
    public string Manufacturer { get; set; } = string.Empty;
    public DateTime ReadStartedUtc { get; set; }
    public DateTime? ReadCompletedUtc { get; set; }
    public List<PortableDeviceObjectRecord> Objects { get; } = new();
    public List<string> Warnings { get; } = new();
    public long TotalFileBytes
    {
        get
        {
            long total = 0;
            foreach (var item in Objects)
                if (!item.IsFolder && item.SizeBytes.HasValue && item.SizeBytes.Value <= long.MaxValue)
                    total += (long)item.SizeBytes.Value;
            return total;
        }
    }
}

public sealed class PortableDeviceObjectRecord
{
    public string ObjectId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string OriginalFileName { get; set; } = string.Empty;
    public Guid? ContentType { get; set; }
    public bool IsFolder { get; set; }
    public ulong? SizeBytes { get; set; }
    public string ParentRelativePath { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string? MetadataError { get; set; }
}
