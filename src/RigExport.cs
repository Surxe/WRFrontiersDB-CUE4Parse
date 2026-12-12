using System.Reflection;
using PropertyInfo = CUE4Parse.MappingsProvider.PropertyInfo;
using CUE4Parse.MappingsProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports.ControlRig;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Exceptions;
using CUE4Parse.UE4.Objects.ControlRig;
using CUE4Parse.UE4.Objects.RigVM;
using CUE4Parse.UE4.Objects.StructUtils;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;

namespace BatchExport
{
    /// <summary>
    /// What a Control Rig needs to run and CUE4Parse leaves out of the JSON. Registered over its classes,
    /// so every rig export gets it.
    /// </summary>
    public static class RigExport
    {
        public static void Register()
        {
            ObjectTypeRegistry.RegisterClass("RigVM", typeof(RigVMWithMemory));
            ObjectTypeRegistry.RegisterClass("RigHierarchy", typeof(RigHierarchyWithControls));
        }
    }

    /// <summary>
    /// A RigVM with the values of its literal and default work memory. CUE4Parse reads each memory's
    /// property list and skips the values (FInstancedPropertyBag). The bytecode indexes these lists.
    /// The RigVMMemory_* classes in the same packages are leftovers of older compiles: their names and
    /// order differ from the live memory, so they can't stand in for it.
    /// </summary>
    public sealed class RigVMWithMemory : URigVM
    {
        private FStructFallback? _literalValues;
        private FStructFallback? _workValues;

        public override void Deserialize(FAssetArchive Ar, long validPos)
        {
            var start = Ar.Position;
            base.Deserialize(Ar, validPos);
            if (LiteralMemoryStorage == null || DefaultWorkMemoryStorage == null)
                return;
            var end = Ar.Position;

            // Walk the fields again (URigVM.Deserialize, the UE 5.4 layout) to find the two memories.
            Ar.Position = start;
            if (FRigVMObjectVersion.Get(Ar) >= FRigVMObjectVersion.Type.AddedVMHashChecks)
                Ar.Read<uint>();
            if (FRigVMObjectVersion.Get(Ar) >= FRigVMObjectVersion.Type.NativizedFunctionAsCallables)
                throw new ParserException(Ar, "RigVM: a newer layout than UE 5.4's; update RigVMWithMemory");
            Ar.ReadArray(() => new FRigVMPropertyPathDescription(Ar));
            Ar.ReadArray(Ar.ReadFName);
            _ = new FRigVMByteCode(Ar);
            Ar.ReadArray(() => new FRigVMParameter(Ar));
            if (OperandToDebugRegisters != null)
                Ar.ReadMap(Ar.Read<FRigVMOperand>, () => Ar.ReadArray(Ar.Read<FRigVMOperand>));
            if (UserDefinedStructGuidToPathName != null)
                Ar.ReadMap(Ar.ReadFString, () => new CUE4Parse.UE4.Objects.UObject.FSoftObjectPath(Ar));
            if (UserDefinedEnumToPathName != null)
                Ar.ReadMap(Ar.ReadFString, () => new CUE4Parse.UE4.Objects.UObject.FSoftObjectPath(Ar));

            _literalValues = ReadValues(Ar, LiteralMemoryStorage);
            _workValues = ReadValues(Ar, DefaultWorkMemoryStorage);
            Ar.Position = end;
        }

        /// <summary>
        /// Reads the memory at the archive's position again, this time with its values. The bag's
        /// struct exists only in the asset, so its property list becomes a temporary type mapping.
        /// </summary>
        private static FStructFallback ReadValues(FAssetArchive Ar, FRigVMMemoryStorageStruct expected)
        {
            var memoryStart = Ar.Position;
            _ = new FRigVMMemoryStorageStruct(Ar);
            var memoryEnd = Ar.Position;
            if (expected.PropertyDescs.Length == 0)
                return new FStructFallback();

            Ar.Position = memoryStart;
            if (FPropertyBagCustomVersion.Get(Ar) < FPropertyBagCustomVersion.Type.ContainerTypes)
                Ar.Read<byte>();
            Ar.ReadBoolean();
            var descs = Ar.ReadArray(() => new FPropertyBagPropertyDesc(Ar));
            var size = Ar.Read<int>();
            if (size != expected.SerialSize || descs.Length != expected.PropertyDescs.Length)
                throw new ParserException(Ar, "RigVM memory: read at the wrong position");
            var valuesStart = Ar.Position;

            var mappings = Ar.Owner?.Mappings ?? throw new ParserException(Ar, "RigVM memory: no type mappings");
            var properties = new Dictionary<int, PropertyInfo>(descs.Length);
            for (var i = 0; i < descs.Length; i++)
                properties[i] = new PropertyInfo(0, descs[i].Name.Text, TypeOf(Ar, descs[i]));
            var typeName = $"RigVMMemory_{Guid.NewGuid():N}";
            mappings.Types[typeName] = new Struct(mappings, typeName, null, properties, descs.Length);
            FStructFallback values;
            try
            {
                values = new FStructFallback(Ar, typeName);
            }
            finally
            {
                mappings.Types.Remove(typeName);
            }

            if (Ar.Position != valuesStart + size)
                throw new ParserException(Ar, $"RigVM memory: read {Ar.Position - valuesStart} of {size} bytes");
            if (values.Properties.Count != descs.Length)
                throw new ParserException(Ar, $"RigVM memory: {values.Properties.Count} values for {descs.Length} properties");
            Ar.Position = memoryEnd;
            return values;
        }

        /// <summary>The property UE builds for a bag entry (CreatePropertyFromDesc, PropertyBag.cpp).</summary>
        private static PropertyType TypeOf(FAssetArchive Ar, FPropertyBagPropertyDesc desc)
        {
            var type = desc.ValueType switch
            {
                EPropertyBagPropertyType.Bool => new PropertyType("BoolProperty"),
                EPropertyBagPropertyType.Byte => new PropertyType("ByteProperty"),
                EPropertyBagPropertyType.Int32 => new PropertyType("IntProperty"),
                EPropertyBagPropertyType.UInt32 => new PropertyType("UInt32Property"),
                EPropertyBagPropertyType.Int64 => new PropertyType("Int64Property"),
                EPropertyBagPropertyType.UInt64 => new PropertyType("UInt64Property"),
                EPropertyBagPropertyType.Float => new PropertyType("FloatProperty"),
                EPropertyBagPropertyType.Double => new PropertyType("DoubleProperty"),
                EPropertyBagPropertyType.Name => new PropertyType("NameProperty"),
                EPropertyBagPropertyType.String => new PropertyType("StrProperty"),
                EPropertyBagPropertyType.Object => new PropertyType("ObjectProperty"),
                EPropertyBagPropertyType.Enum => new PropertyType("EnumProperty",
                    innerType: new PropertyType("ByteProperty"), enumName: desc.ValueTypeObject.Name, isEnumAsByte: true),
                EPropertyBagPropertyType.Struct => new PropertyType("StructProperty", structType: desc.ValueTypeObject.Name),
                _ => throw new ParserException(Ar, $"RigVM memory: {desc.Name.Text} has the unhandled type {desc.ValueType}")
            };
            foreach (var container in desc.ContainerTypes.Types ?? [])
            {
                if (container != EPropertyBagContainerType.Array)
                    throw new ParserException(Ar, $"RigVM memory: {desc.Name.Text} has the unhandled container {container}");
                type = new PropertyType("ArrayProperty", innerType: type);
            }
            return type;
        }

        protected override void WriteJson(JsonWriter writer, JsonSerializer serializer)
        {
            base.WriteJson(writer, serializer);
            WriteValues(writer, serializer, "LiteralMemoryValues", _literalValues);
            WriteValues(writer, serializer, "DefaultWorkMemoryValues", _workValues);
        }

        private static void WriteValues(JsonWriter writer, JsonSerializer serializer, string name, FStructFallback? values)
        {
            if (values == null)
                return;
            writer.WritePropertyName(name);
            serializer.Serialize(writer, values);
        }
    }

    /// <summary>
    /// A rig hierarchy with what the JSON of its elements leaves out: the parents of the controls and
    /// nulls (CUE4Parse keeps them as dictionary keys, which serialize to a type name), and the
    /// controls' settings and offsets, which it reads into private fields.
    /// </summary>
    public sealed class RigHierarchyWithControls : URigHierarchy
    {
        private static readonly FieldInfo SettingsField = PrivateField("Settings");
        private static readonly FieldInfo OffsetField = PrivateField("Offset");

        private static FieldInfo PrivateField(string name) =>
            typeof(FRigControlElement).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new MissingFieldException(nameof(FRigControlElement), name);

        protected override void WriteJson(JsonWriter writer, JsonSerializer serializer)
        {
            base.WriteJson(writer, serializer);
            WriteByName<FRigNullElement>(writer, "Nulls", element => WriteParents(writer, serializer, element));
            WriteByName<FRigControlElement>(writer, "Controls", element =>
            {
                WriteParents(writer, serializer, element);
                writer.WritePropertyName("Settings");
                serializer.Serialize(writer, SettingsField.GetValue(element));
                writer.WritePropertyName("Offset");
                serializer.Serialize(writer, OffsetField.GetValue(element));
            });
        }

        private void WriteByName<T>(JsonWriter writer, string name, Action<T> write) where T : FRigBaseElement
        {
            writer.WritePropertyName(name);
            writer.WriteStartObject();
            foreach (var element in Elements.OfType<T>())
            {
                writer.WritePropertyName(element.LoadedKey.Name.Text);
                writer.WriteStartObject();
                write(element);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        private static void WriteParents(JsonWriter writer, JsonSerializer serializer, FRigMultiParentElement element)
        {
            writer.WritePropertyName("Parents");
            writer.WriteStartArray();
            foreach (var (key, index) in element.IndexLookup.OrderBy(parent => parent.Value))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("Key");
                serializer.Serialize(writer, key);
                writer.WritePropertyName("InitialWeight");
                serializer.Serialize(writer, element.ParentConstraints[index].InitialWeight);
                writer.WritePropertyName("Weight");
                serializer.Serialize(writer, element.ParentConstraints[index].Weight);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
    }
}
