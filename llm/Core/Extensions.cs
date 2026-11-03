using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Peach.Core;
using Peach.Core.Dom;
using Peach.Core.IO;

[assembly: PluginAssembly]

namespace Peach.LLM.Core;

public static class Extensions
{
    /// <summary>
    /// Sets the mutated value from an unwrapped CLR value. Byte arrays and
    /// BitwiseStreams replace the raw encoding and enable TypeTransform;
    /// scalar values clear TypeTransform and use the element's normal encoding.
    /// Other mutation overrides are preserved. Relations and fixups still apply
    /// unless separately overridden by the caller.
    /// </summary>
    /// <remarks>
    /// Supports integral types, enums, bool, float/double, char, string, byte[]
    /// and BitwiseStream. Non-null nullable values use their underlying type.
    /// Null and unsupported values are rejected before changing the element.
    /// This method does not validate protocol constraints or initialize siblings.
    /// </remarks>
    public static void SetValue<T>(this DataElement obj, T value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(value);

        var variant = MutationValue(value);
        var flags = obj.mutationFlags & ~MutateOverride.TypeTransform;
        if (variant.GetVariantType() == Variant.VariantType.BitStream)
            flags |= MutateOverride.TypeTransform;

        obj.mutationFlags = flags;
        // The setter invalidates the element and its ancestors after the flags
        // and value have both been updated, including previously cached output.
        obj.MutatedValue = variant;
    }

    private static Variant MutationValue(object value)
    {
        return value switch
        {
            BitwiseStream stream => new Variant(stream),
            byte[] bytes => new Variant(bytes),
            string text => new Variant(text),
            char character => new Variant(character.ToString()),
            bool boolean => new Variant(boolean),
            sbyte number => new Variant((int)number),
            byte number => new Variant((int)number),
            short number => new Variant((int)number),
            ushort number => new Variant((int)number),
            int number => new Variant(number),
            uint number => new Variant((ulong)number),
            long number => new Variant(number),
            ulong number => new Variant(number),
            float number => new Variant((double)number),
            double number => new Variant(number),
            Enum enumeration => MutationValue(Convert.ChangeType(enumeration,
                Enum.GetUnderlyingType(enumeration.GetType()), CultureInfo.InvariantCulture)),
            _ => throw new NotSupportedException($"Cannot set a DataElement value from {value.GetType().FullName}.")
        };
    }

    /// <summary>
    /// Matches a rooted DSL path. items[] matches expanded items_0,
    /// items_1, etc. beneath the items Array, including nested arrays.
    /// All Optional ancestors must exist. The target's own presence is not
    /// checked, so an absent Optional can still be selected by an Add mutator.
    /// Null elements and invalid paths return false. No regex is used.
    /// </summary>
    public static bool MatchesPath(this DataElement obj, string path)
    {
        if (obj is null || !DslPath.TryParse(path, out var parts))
            return false;

        for (var ancestor = obj.parent; ancestor is not null; ancestor = ancestor.parent)
            if (ancestor is Peach.LLM.Core.Dom.Optional optional && !optional.Exists)
                return false;

        for (int i = parts.Length - 1; i >= 0; --i)
        {
            var part = parts[i];
            if (obj is null)
                return false;

            if (part.IsItem)
            {
                if (obj.parent is not Peach.Core.Dom.Array array || !DslPath.IsArrayItem(obj, array, part.Name))
                    return false;
                obj = obj.parent;
            }

            if (!string.Equals(obj.Name, part.Name, StringComparison.Ordinal))
                return false;
            obj = obj.parent;
        }
        return obj is null;
    }

    /// <summary>
    /// Gets the current value after validating the element's semantic type.
    /// Numbers require Number/Flag/Flags, text requires String; all elements support byte[].
    /// Byte data uses binary numeric representations (little-endian by default),
    /// or the element's encoding / UTF-8 when converting strings.
    /// </summary>
    public static T Get<T>(this DataElement obj)
    {
        ArgumentNullException.ThrowIfNull(obj);

        var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        ValidateValueElement(obj, type);
        // Number.Value applies the configured bit width and endianness, even
        // when its internal numeric value is represented as text.
        if (type == typeof(byte[]) && obj is Number)
            return (T)(object)ReadValueBytes(obj.Value);
        var value = obj.InternalValue;
        if (type == typeof(Variant))
            return (T)(object)value;
        if (value is null)
        {
            if (!typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) is not null)
                return default;
            throw new InvalidCastException("The DataElement has no value.");
        }

        object source = value.GetVariantType() switch
        {
            Variant.VariantType.Int => (int)value,
            Variant.VariantType.Long => (long)value,
            Variant.VariantType.ULong => (ulong)value,
            Variant.VariantType.Double => (double)value,
            Variant.VariantType.Boolean => (bool)value,
            Variant.VariantType.String => (string)value,
            Variant.VariantType.ByteString => (byte[])value,
            Variant.VariantType.BitStream => (BitwiseStream)value,
            _ => throw new NotSupportedException($"Unsupported DataElement value type: {value.GetVariantType()}")
        };

        if (obj is Flags flags && source is BitwiseStream flagStream &&
            type != typeof(byte[]) && type != typeof(BitwiseStream) && type != typeof(BitStream))
            source = ReadFlagsNumber(flags, flagStream);

        if (type.IsInstanceOfType(source))
            return (T)source;

        var encoding = (obj as Peach.Core.Dom.String)?.Encoding ?? Peach.Core.Encoding.UTF8;
        if (type == typeof(byte[]) || type == typeof(BitwiseStream) || type == typeof(BitStream))
        {
            var bytes = source switch
            {
                byte[] data => data,
                string textValue => encoding.GetBytes(textValue),
                BitwiseStream bitStream => ReadValueBytes(bitStream),
                _ => ScalarValueBytes(obj, source)
            };
            if (type == typeof(byte[]))
                return (T)(object)bytes;
            return (T)(object)new BitStream(bytes);
        }

        var binary = source as byte[];
        if (source is BitwiseStream stream)
            binary = ReadValueBytes(stream);
        if (binary is not null)
        {
            if (type == typeof(string) || type == typeof(char))
                return (T)Convert.ChangeType(encoding.GetString(binary), type, CultureInfo.InvariantCulture);
            source = BinaryValue(binary, type.IsEnum ? Enum.GetUnderlyingType(type) : type,
                (obj as Number)?.LittleEndian ?? true);
        }

        if (type == typeof(string))
            return (T)(object)Convert.ToString(source, CultureInfo.InvariantCulture);

        var enumType = type.IsEnum ? type : null;
        if (enumType is not null)
        {
            if (source is string enumText && Enum.TryParse(enumType, enumText.Trim(), true, out var enumValue))
                return (T)enumValue;
            type = Enum.GetUnderlyingType(enumType);
        }

        if (source is string text)
        {
            text = text.Trim();
            if (type == typeof(bool) && bool.TryParse(text, out var boolean))
                return (T)(object)boolean;
            // Accept hexadecimal strings as well as decimal numeric strings.
            var hex = text.StartsWith('+') || text.StartsWith('-')
                ? text[1..] : text;
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                var number = ulong.Parse(hex[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                source = text.StartsWith('-') ? -(decimal)number : (decimal)number;
            }
            else
            {
                source = text;
            }
        }

        if (type == typeof(bool))
            return (T)(object)(Convert.ToDouble(source, CultureInfo.InvariantCulture) != 0);

        // Match numeric casts (truncate fractions), but retain overflow checks.
        if (Type.GetTypeCode(type) is TypeCode.SByte or TypeCode.Byte or
            TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or
            TypeCode.Int64 or TypeCode.UInt64)
            source = decimal.Truncate(Convert.ToDecimal(source, CultureInfo.InvariantCulture));

        var result = Convert.ChangeType(source, type, CultureInfo.InvariantCulture);
        return (T)(enumType is null ? result : Enum.ToObject(enumType, result));
    }

    private static void ValidateValueElement(DataElement obj, Type type)
    {
        // All elements allow access to their raw Variant or byte representation.
        if (type == typeof(Variant) || type == typeof(byte[]))
            return;

        Type elementType;
        if (type == typeof(BitwiseStream) || type == typeof(BitStream))
            elementType = typeof(Blob);
        else if (type == typeof(string) || type == typeof(char))
            elementType = typeof(Peach.Core.Dom.String);
        else if (type.IsEnum)
            elementType = typeof(Number);
        else
        {
            elementType = Type.GetTypeCode(type) switch
            {
                TypeCode.Boolean or TypeCode.SByte or TypeCode.Byte or
                TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or
                TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double or
                TypeCode.Decimal => typeof(Number),
                _ => throw new NotSupportedException($"Cannot get a DataElement value as {type.FullName}.")
            };
        }

        if (!elementType.IsInstanceOfType(obj) && !(elementType == typeof(Number) && obj is Flags))
            throw new InvalidCastException($"Getting {type.FullName} requires a " +
                $"{(elementType == typeof(Number) ? "Number/Flag/Flags" : elementType.Name)} " +
                $"element, but '{obj.Name}' is {obj.GetType().FullName}.");
    }

    private static ulong ReadFlagsNumber(Flags flags, BitwiseStream stream)
    {
        var length = flags.lengthAsBits;
        if (length is < 1 or > 64)
            throw new InvalidCastException("Flags numeric conversion requires one to 64 bits.");

        var position = stream.PositionBits;
        try
        {
            stream.SeekBits(0, SeekOrigin.Begin);
            if (stream.ReadBits(out var bits, (int)length) != length)
                throw new InvalidCastException("Could not read the complete Flags value.");
            var endian = flags.LittleEndian ? Endian.Little : Endian.Big;
            return endian.GetUInt64(bits, (int)length);
        }
        finally
        {
            stream.SeekBits(position, SeekOrigin.Begin);
        }
    }

    private static byte[] ScalarValueBytes(DataElement obj, object value)
    {
        // Number serialization preserves the model's bit width and byte order.
        if (obj is Number)
            return ReadValueBytes(obj.Value);

        if (value is bool boolean)
            return [boolean ? (byte)1 : (byte)0];

        var bytes = value switch
        {
            int number => BitConverter.GetBytes(number),
            long number => BitConverter.GetBytes(number),
            ulong number => BitConverter.GetBytes(number),
            double number => BitConverter.GetBytes(number),
            _ => throw new NotSupportedException($"Cannot convert {value.GetType().FullName} to bytes.")
        };
        if (!BitConverter.IsLittleEndian)
            System.Array.Reverse(bytes);
        return bytes;
    }

    private static object BinaryValue(byte[] bytes, Type type, bool littleEndian)
    {
        if (bytes.Length == 0)
            throw new InvalidCastException($"Cannot convert empty byte data to {type.FullName}.");

        if (type == typeof(bool))
            return bytes.Any(b => b != 0);

        // Floating-point values use IEEE 754; char is a UTF-16 code unit.
        if (type == typeof(float) || type == typeof(double) || type == typeof(char) || type == typeof(decimal))
        {
            var size = type == typeof(float) ? 4 : type == typeof(double) ? 8 : type == typeof(char) ? 2 : 16;
            if (bytes.Length != size)
                throw new InvalidCastException($"{type.Name} requires exactly {size} bytes.");
            var buffer = (byte[])bytes.Clone();
            if (littleEndian != BitConverter.IsLittleEndian)
            {
                // A decimal consists of four Int32 words: low, middle, high, flags.
                if (type == typeof(decimal))
                    for (int i = 0; i < 16; i += 4)
                        System.Array.Reverse(buffer, i, 4);
                else
                    System.Array.Reverse(buffer);
            }
            if (type == typeof(float)) return BitConverter.ToSingle(buffer, 0);
            if (type == typeof(double)) return BitConverter.ToDouble(buffer, 0);
            if (type == typeof(char)) return BitConverter.ToChar(buffer, 0);
            return new decimal([
                BitConverter.ToInt32(buffer, 0), BitConverter.ToInt32(buffer, 4),
                BitConverter.ToInt32(buffer, 8), BitConverter.ToInt32(buffer, 12)
            ]);
        }

        var code = Type.GetTypeCode(type);
        var signed = code is TypeCode.SByte or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64;
        var unsigned = code is TypeCode.Byte or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64;
        if (!signed && !unsigned)
            throw new NotSupportedException($"Cannot convert byte data to {type.FullName}.");
        if (bytes.Length > 8)
            throw new InvalidCastException("Integer conversion supports one to eight bytes.");

        ulong number = 0;
        for (int i = 0; i < bytes.Length; i++)
            number = (number << 8) | bytes[littleEndian ? bytes.Length - i - 1 : i];

        // Interpret signed inputs as two's complement, extending their sign.
        if (signed)
        {
            var bits = bytes.Length * 8;
            if (bits < 64 && (number & (1UL << (bits - 1))) != 0)
                number |= ulong.MaxValue << bits;
            return (decimal)unchecked((long)number);
        }
        return (decimal)number;
    }

    private static byte[] ReadValueBytes(BitwiseStream stream)
    {
        var position = stream.PositionBits;
        try
        {
            stream.SeekBits(0, SeekOrigin.Begin);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        finally
        {
            stream.SeekBits(position, SeekOrigin.Begin);
        }
    }

    public static byte[] Bytes(this DataElement obj)
    {
        if (obj is Number)
            return ReadValueBytes(obj.Value);
        if (obj is Peach.Core.Dom.String str && str.InternalValue.GetVariantType() == Variant.VariantType.String)
            return System.Text.Encoding.ASCII.GetBytes((string)str.InternalValue);
        try
        {
            var bs = (BitwiseStream)obj.InternalValue;
            if (bs is not null)
            {
                long pos = bs.PositionBits;
                bs.SeekBits(0, SeekOrigin.Begin);
                using var ms = new MemoryStream();
                bs.CopyTo(ms);
                bs.SeekBits(pos, SeekOrigin.Begin);
                return ms.ToArray();
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Exception in Bytes(): {e}");
            Console.Error.WriteLine(e.StackTrace);
        }
        return [];
    }
}
