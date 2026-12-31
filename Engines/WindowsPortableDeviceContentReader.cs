using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Threading;
using System.Runtime.InteropServices.ComTypes;

namespace ExpertNormCAD.Engines;

/// <summary>
/// WPD reader and exporter. It enumerates metadata and streams file payloads off-device;
/// it never invokes a device-side write, delete, move or copy operation.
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
    private static readonly WpdPropertyKey DefaultResource = new(new Guid("E81E79BE-34F0-41BF-B53F-F1A06AE87842"), 0);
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
            DeviceId = device.DeviceId,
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
            if (content == null)
                throw new InvalidOperationException("WPD Content() вернул пустой COM-объект при успешном HRESULT.");
            Marshal.ThrowExceptionForHR(content.Properties(out properties));
            if (properties == null)
                throw new InvalidOperationException("WPD Properties() вернул пустой COM-объект при успешном HRESULT.");

            var keyType = Type.GetTypeFromCLSID(KeyCollectionClassId, throwOnError: true)
                ?? throw new InvalidOperationException("Не найден WPD KeyCollection.");
            object keyObject = Activator.CreateInstance(keyType)
                ?? throw new InvalidOperationException("Не удалось создать WPD KeyCollection.");
            keys = (IPortableDeviceKeyCollection)keyObject;
            WpdPropertyKey objectNameKey = ObjectName;
            WpdPropertyKey originalFileNameKey = OriginalFileName;
            WpdPropertyKey contentTypeKey = ContentType;
            WpdPropertyKey objectSizeKey = ObjectSize;
            Marshal.ThrowExceptionForHR(keys.Add(ref objectNameKey));
            Marshal.ThrowExceptionForHR(keys.Add(ref originalFileNameKey));
            Marshal.ThrowExceptionForHR(keys.Add(ref contentTypeKey));
            Marshal.ThrowExceptionForHR(keys.Add(ref objectSizeKey));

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
                var siblingComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                                if (!siblingComponents.Add(component))
                                {
                                    string suffix = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(objectId))).Substring(0, 8);
                                    component = Path.GetFileNameWithoutExtension(component) + "__" + suffix + Path.GetExtension(component);
                                    siblingComponents.Add(component);
                                }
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

    public static PortableDeviceCopyResult CopyAll(
        PortableDeviceDescriptor device,
        PortableDeviceContentInventory inventory,
        string destinationRoot,
        IProgress<PortableDeviceCopyProgress>? progress = null,
        CancellationToken token = default)
    {
        if (device == null) throw new ArgumentNullException(nameof(device));
        if (inventory == null) throw new ArgumentNullException(nameof(inventory));
        if (!string.Equals(device.DeviceId, inventory.DeviceId, StringComparison.Ordinal))
            throw new InvalidOperationException("Выбранное MTP-устройство отличается от устройства, для которого прочитана структура.");
        if (string.IsNullOrWhiteSpace(destinationRoot))
            throw new ArgumentException("Не задана папка назначения.", nameof(destinationRoot));

        string root = Path.GetFullPath(destinationRoot);
        Directory.CreateDirectory(root);
        var result = new PortableDeviceCopyResult { DestinationRoot = root };
        object? deviceObject = null;
        IPortableDevice? portableDevice = null;
        IPortableDeviceContent? content = null;
        IPortableDeviceResources? resources = null;
        try
        {
            var deviceType = Type.GetTypeFromCLSID(PortableDeviceClassId, throwOnError: true)
                ?? throw new InvalidOperationException("Windows Portable Device API недоступен.");
            deviceObject = Activator.CreateInstance(deviceType)
                ?? throw new InvalidOperationException("Не удалось создать WPD-сеанс.");
            portableDevice = (IPortableDevice)deviceObject;
            Marshal.ThrowExceptionForHR(portableDevice.Open(device.DeviceId, null));
            Marshal.ThrowExceptionForHR(portableDevice.Content(out content));
            Marshal.ThrowExceptionForHR(content.Transfer(out resources));

            foreach (var folder in inventory.Objects)
            {
                if (token.IsCancellationRequested)
                {
                    result.WasCancelled = true;
                    return result;
                }
                if (!folder.IsFolder) continue;
                string folderPath = ResolveDestinationPath(root, folder.RelativePath);
                Directory.CreateDirectory(folderPath);
                result.CreatedFolders++;
            }

            foreach (var item in inventory.Objects)
            {
                if (token.IsCancellationRequested)
                {
                    result.WasCancelled = true;
                    break;
                }
                if (item.IsFolder) continue;
                result.TotalFiles++;
                string target = ResolveDestinationPath(root, item.RelativePath);
                string? temp = null;
                bool alreadyPresent = false;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    WpdPropertyKey resourceKey = DefaultResource;
                    uint optimalBufferSize = 0;
                    IStream? sourceStream = null;
                    Marshal.ThrowExceptionForHR(resources.GetStream(item.ObjectId, ref resourceKey, 0,
                        ref optimalBufferSize, out sourceStream));
                    if (sourceStream == null)
                        throw new IOException("Устройство не предоставило поток данных файла.");

                    try
                    {
                        temp = target + ".expertNormCAD-" + Guid.NewGuid().ToString("N") + ".partial";
                        long bytesWritten = 0;
                        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                            1024 * 1024, FileOptions.SequentialScan))
                        {
                            byte[] buffer = new byte[optimalBufferSize is > 0 and <= 4 * 1024 * 1024
                                ? Math.Max(64 * 1024, (int)optimalBufferSize)
                                : 1024 * 1024];
                            IntPtr bytesReadPointer = Marshal.AllocHGlobal(sizeof(int));
                            try
                            {
                                while (true)
                                {
                                    token.ThrowIfCancellationRequested();
                                    Marshal.WriteInt32(bytesReadPointer, 0);
                                    sourceStream.Read(buffer, buffer.Length, bytesReadPointer);
                                    int bytesRead = Marshal.ReadInt32(bytesReadPointer);
                                    if (bytesRead < 0 || bytesRead > buffer.Length)
                                        throw new IOException("WPD вернул некорректный размер блока данных.");
                                    if (bytesRead == 0) break;
                                    output.Write(buffer, 0, bytesRead);
                                    bytesWritten += bytesRead;
                                    progress?.Report(new PortableDeviceCopyProgress(result, item.RelativePath, bytesWritten));
                                }
                                output.Flush(true);
                            }
                            finally
                            {
                                Marshal.FreeHGlobal(bytesReadPointer);
                            }
                        }

                        if (item.SizeBytes.HasValue && item.SizeBytes.Value != (ulong)bytesWritten)
                            throw new IOException($"Размер копии ({bytesWritten:N0}) не совпал с размером устройства ({item.SizeBytes.Value:N0}); файл не опубликован.");

                        string hash = ComputeSha256(temp);
                        if (File.Exists(target))
                        {
                            string existingHash = ComputeSha256(target);
                            if (string.Equals(hash, existingHash, StringComparison.OrdinalIgnoreCase))
                            {
                                File.Delete(temp);
                                temp = null;
                                result.AlreadyPresent++;
                                alreadyPresent = true;
                            }
                            else
                            {
                                throw new IOException("В папке назначения уже есть файл с другим содержимым; исходный файл назначения не перезаписан.");
                            }
                        }
                        else
                        {
                            File.Move(temp, target, overwrite: false);
                            temp = null;
                            result.CopiedFiles++;
                            result.CopiedBytes += bytesWritten;
                        }

                        result.Files.Add(new PortableDeviceCopiedFile
                        {
                            RelativePath = item.RelativePath,
                            SizeBytes = bytesWritten,
                            Sha256 = hash,
                            AlreadyPresent = alreadyPresent
                        });
                    }
                    finally
                    {
                        ReleaseCom(sourceStream);
                    }
                }
                catch (OperationCanceledException)
                {
                    if (temp != null && File.Exists(temp)) File.Delete(temp);
                    result.WasCancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    if (temp != null && File.Exists(temp))
                    {
                        try { File.Delete(temp); } catch { }
                    }
                    result.Errors.Add(item.RelativePath + " — " + ex.GetType().Name + ": " + ex.Message);
                }
                progress?.Report(new PortableDeviceCopyProgress(result, item.RelativePath));
            }
            result.WasCancelled |= token.IsCancellationRequested;
            return result;
        }
        finally
        {
            ReleaseCom(resources);
            ReleaseCom(content);
            if (portableDevice != null)
            {
                try { portableDevice.Close(); } catch { }
            }
            ReleaseCom(portableDevice);
            if (deviceObject != null && Marshal.IsComObject(deviceObject) &&
                !ReferenceEquals(deviceObject, portableDevice))
                Marshal.ReleaseComObject(deviceObject);
        }
    }

    private static string ResolveDestinationPath(string root, string relativePath)
    {
        string fullRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Путь объекта выходит за пределы выбранной папки назначения.");
        return fullPath;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static PortableDeviceObjectRecord ReadObjectProperties(
        IPortableDeviceProperties properties, IPortableDeviceKeyCollection keys, string objectId)
    {
        if (properties == null)
            throw new InvalidOperationException("WPD Properties interface is null before GetValues.");
        if (keys == null)
            throw new InvalidOperationException("WPD key collection is null before GetValues.");
        if (string.IsNullOrWhiteSpace(objectId))
            throw new ArgumentException("WPD object ID is empty.", nameof(objectId));
        var record = new PortableDeviceObjectRecord { ObjectId = objectId };
        IPortableDeviceValues? values = null;
        try
        {
            RefineRequestedKeys(properties, keys, objectId);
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

    private static void RefineRequestedKeys(IPortableDeviceProperties properties,
        IPortableDeviceKeyCollection requested, string objectId)
    {
        IPortableDeviceKeyCollection? supported = null;
        try
        {
            // Restore the complete known key set first. If the device does not implement
            // GetSupportedProperties, GetValues still gets a conservative fallback request.
            requested.Clear();
            WpdPropertyKey[] known = { ObjectName, OriginalFileName, ContentType, ObjectSize };
            foreach (var key in known)
            {
                var copy = key;
                requested.Add(ref copy);
            }

            int hr = properties.GetSupportedProperties(objectId, out supported);
            if (hr < 0 || supported == null)
                return;
            if (supported.GetCount(out uint count) < 0 || count == 0)
                return;

            var available = new HashSet<(Guid FormatId, uint PropertyId)>();
            for (uint i = 0; i < count; i++)
            {
                if (supported.GetAt(i, out WpdPropertyKey key) < 0)
                    continue;
                available.Add((key.FormatId, key.PropertyId));
            }

            var matching = new List<WpdPropertyKey>();
            foreach (var key in known)
                if (available.Contains((key.FormatId, key.PropertyId)))
                    matching.Add(key);
            if (matching.Count == 0)
                return;

            requested.Clear();
            foreach (var key in matching)
            {
                var copy = key;
                requested.Add(ref copy);
            }
        }
        catch
        {
            // Keep the all-known-key fallback. Individual getters below remain guarded.
        }
        finally
        {
            ReleaseCom(supported);
        }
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
        [PreserveSig] int Transfer(out IPortableDeviceResources resources);
        [PreserveSig] int CreateObjectWithPropertiesOnly(IntPtr values, out IntPtr objectId);
        [PreserveSig] int CreateObjectWithPropertiesAndData(IntPtr values, out IStream stream,
            ref uint optimalBufferSize, out IntPtr cookie);
        [PreserveSig] int Delete(uint options, IntPtr objectIds, out IntPtr results);
        [PreserveSig] int GetObjectIDsFromPersistentUniqueIDs(IntPtr persistentUniqueIds, out IntPtr objectIds);
        [PreserveSig] int Cancel();
        [PreserveSig] int Move(IntPtr objectIds, [MarshalAs(UnmanagedType.LPWStr)] string destinationFolderObjectId, out IntPtr results);
        [PreserveSig] int Copy(IntPtr objectIds, [MarshalAs(UnmanagedType.LPWStr)] string destinationFolderObjectId, out IntPtr results);
    }

    [ComImport, Guid("FD8878AC-D841-4D17-891C-E6829CDB6934"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceResources
    {
        [PreserveSig] int GetSupportedResources([MarshalAs(UnmanagedType.LPWStr)] string objectId, out IntPtr keys);
        [PreserveSig] int GetResourceAttributes([MarshalAs(UnmanagedType.LPWStr)] string objectId, ref WpdPropertyKey key, out IPortableDeviceValues attributes);
        [PreserveSig] int GetStream([MarshalAs(UnmanagedType.LPWStr)] string objectId, ref WpdPropertyKey key,
            uint mode, ref uint optimalBufferSize, out IStream stream);
        [PreserveSig] int Delete([MarshalAs(UnmanagedType.LPWStr)] string objectId, IntPtr keys);
        [PreserveSig] int Cancel();
        [PreserveSig] int CreateResource(IPortableDeviceValues attributes, out IStream data,
            ref uint optimalWriteBufferSize, out IntPtr cookie);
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
        [PreserveSig] int GetSupportedProperties([MarshalAs(UnmanagedType.LPWStr)] string objectId, out IPortableDeviceKeyCollection keys);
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
    internal string DeviceId { get; set; } = string.Empty;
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
            {
                if (item.IsFolder || !item.SizeBytes.HasValue || item.SizeBytes.Value > long.MaxValue)
                    continue;
                long size = (long)item.SizeBytes.Value;
                if (total > long.MaxValue - size)
                    return long.MaxValue;
                total += size;
            }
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


public sealed class PortableDeviceCopyResult
{
    public string DestinationRoot { get; set; } = string.Empty;
    public int TotalFiles { get; set; }
    public int CopiedFiles { get; set; }
    public int AlreadyPresent { get; set; }
    public int CreatedFolders { get; set; }
    public long CopiedBytes { get; set; }
    public bool WasCancelled { get; set; }
    public List<string> Errors { get; } = new();
    public List<PortableDeviceCopiedFile> Files { get; } = new();
}

public sealed class PortableDeviceCopiedFile
{
    public string RelativePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public bool AlreadyPresent { get; set; }
}

public sealed class PortableDeviceCopyProgress
{
    public PortableDeviceCopyProgress(PortableDeviceCopyResult result, string currentRelativePath, long currentFileBytes = 0)
    {
        TotalFiles = result.TotalFiles;
        CopiedFiles = result.CopiedFiles;
        AlreadyPresent = result.AlreadyPresent;
        CopiedBytes = result.CopiedBytes;
        CurrentRelativePath = currentRelativePath;
        CurrentFileBytes = currentFileBytes;
    }

    public int TotalFiles { get; }
    public int CopiedFiles { get; }
    public int AlreadyPresent { get; }
    public long CopiedBytes { get; }
    public string CurrentRelativePath { get; }
    public long CurrentFileBytes { get; }
}
