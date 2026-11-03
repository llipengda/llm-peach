using System;
using System.Globalization;
using NUnit.Framework;
using Peach.Core;
using Peach.Core.Dom;
using Peach.Core.IO;
using Peach.LLM.Core;
using DomArray = Peach.Core.Dom.Array;
using DomString = Peach.Core.Dom.String;

namespace Peach.LLM.Test
{
    [TestFixture]
    public class ExtensionsTests
    {
        private enum PacketKind : ushort { Data = 42 }
        private enum WidePacketKind : ulong { Maximum = ulong.MaxValue }

        [TestCase(true, new byte[] { 0x34, 0x12 })]
        [TestCase(false, new byte[] { 0x12, 0x34 })]
        public void SetValueSwitchesBetweenRawEncodingAndNumbers(bool littleEndian, byte[] encoded)
        {
            var number = new Number("value") { length = 16, LittleEndian = littleEndian };
            var model = new DataModel("Root");
            model.Add(number);
            var overrides = MutateOverride.Relations | MutateOverride.Fixup | MutateOverride.TypeConstraints;
            number.mutationFlags = overrides;

            for (var iteration = 0; iteration < 3; ++iteration)
            {
                // Raw data deliberately bypasses the Number's normal two-byte width.
                number.SetValue(new BitStream(new byte[] { 0xff }));
                Assert.That(model.Bytes(), Is.EqualTo(new byte[] { 0xff }));
                Assert.That(number.mutationFlags, Is.EqualTo(overrides | MutateOverride.TypeTransform));

                number.SetValue(0x1234UL);
                Assert.That(number.mutationFlags, Is.EqualTo(overrides));
                Assert.That(model.Bytes(), Is.EqualTo(encoded));
            }
        }

        [Test]
        public void SetValueSwitchesBetweenRawBytesAndEncodedText()
        {
            var text = new DomString("text") { stringType = StringType.utf8 };
            text.mutationFlags = MutateOverride.Transformer;
            text.SetValue(new byte[] { 0xff, 0x00 });
            Assert.That(TestSupport.ReadBytes(text.Value), Is.EqualTo(new byte[] { 0xff, 0x00 }));
            Assert.That(text.mutationFlags, Is.EqualTo(MutateOverride.Transformer | MutateOverride.TypeTransform));

            text.SetValue("桃");
            Assert.That(text.mutationFlags, Is.EqualTo(MutateOverride.Transformer));
            Assert.That(TestSupport.ReadBytes(text.Value), Is.EqualTo(new byte[] { 0xe6, 0xa1, 0x83 }));
            text.SetValue('A');
            Assert.That(TestSupport.ReadBytes(text.Value), Is.EqualTo(new byte[] { 65 }));
        }

        [Test]
        public void SetValueTreatsBoxedStreamsAndBytesAsRawEncoding()
        {
            var model = TestSupport.ParseModel("<Flags name='flags' size='8'>" +
                "<Flag name='value' position='0' size='8'/></Flags>");
            object bytes = new byte[] { 0xa5 };
            model[0].SetValue(bytes);
            Assert.That(model.Bytes(), Is.EqualTo(new byte[] { 0xa5 }));

            BitwiseStream stream = new BitStream(new byte[] { 0x5a });
            model[0].SetValue(stream);
            Assert.That(model.Bytes(), Is.EqualTo(new byte[] { 0x5a }));
            Assert.That((BitwiseStream)model[0].MutatedValue, Is.SameAs(stream));

            var blob = new Blob("payload");
            blob.SetValue(System.Array.Empty<byte>());
            Assert.That(blob.Bytes(), Is.Empty);
        }

        [Test]
        public void SetValueWrapsIntegralValuesWithoutLosingRange()
        {
            var number = new Number("value") { length = 64 };
            object[] values = { (sbyte)-1, (byte)255, (short)-2, ushort.MaxValue,
                -3, uint.MaxValue, long.MinValue, ulong.MaxValue, WidePacketKind.Maximum };
            string[] expected = { "-1", "255", "-2", "65535", "-3", "4294967295",
                "-9223372036854775808", "18446744073709551615", "18446744073709551615" };
            for (var i = 0; i < values.Length; ++i)
            {
                number.SetValue(values[i]);
                Assert.That(number.MutatedValue.ToString(), Is.EqualTo(expected[i]));
            }
            number.SetValue(ulong.MaxValue);
            Assert.That(number.Bytes(), Is.EqualTo(new byte[] { 255, 255, 255, 255, 255, 255, 255, 255 }));
            number.SetValue(PacketKind.Data);
            Assert.That(number.Get<int>(), Is.EqualTo(42));
            int? nullable = 23;
            number.SetValue(nullable);
            Assert.That(number.Get<int>(), Is.EqualTo(23));
        }

        [Test]
        public void SetValueWrapsBooleanAndFloatingPointValues()
        {
            var number = new Number("value");
            number.SetValue(true);
            Assert.That((bool)number.MutatedValue, Is.True);
            number.SetValue(1.25f);
            Assert.That((double)number.MutatedValue, Is.EqualTo(1.25));
            number.SetValue(-2.5);
            Assert.That((double)number.MutatedValue, Is.EqualTo(-2.5));
        }

        [Test]
        public void SetValuePreservesRelationsUnlessExplicitlyOverridden()
        {
            var model = TestSupport.ParseModel("<Number name='size' size='8'>" +
                "<Relation type='size' of='payload'/></Number><Blob name='payload' value='AB'/>");
            model[0].SetValue(new byte[] { 0xff });
            Assert.That(model.Bytes(), Is.EqualTo(new byte[] { 255, 65, 66 }));
            model[0].SetValue(9);
            Assert.That(model.Bytes(), Is.EqualTo(new byte[] { 2, 65, 66 }));
            model[0].mutationFlags |= MutateOverride.Relations;
            model[0].SetValue(9);
            Assert.That(model.Bytes(), Is.EqualTo(new byte[] { 9, 65, 66 }));
        }

        [Test]
        public void SetValueRejectsNullAndUnsupportedInputsWithoutChangingTheElement()
        {
            var number = new Number("value");
            number.SetValue(new byte[] { 0xff });
            var previous = number.MutatedValue;
            var flags = number.mutationFlags;
            Assert.Throws<ArgumentNullException>(() => ((DataElement)null).SetValue(1));
            Assert.Throws<ArgumentNullException>(() => number.SetValue<string>(null));
            Assert.Throws<ArgumentNullException>(() => number.SetValue<int?>(null));
            Assert.Throws<NotSupportedException>(() => number.SetValue(DateTime.MinValue));
            // Variant has no decimal representation; do not silently round to double.
            Assert.Throws<NotSupportedException>(() => number.SetValue(decimal.MaxValue));
            Assert.That(number.MutatedValue, Is.SameAs(previous));
            Assert.That(number.mutationFlags, Is.EqualTo(flags));
            Assert.That(number.Bytes(), Is.EqualTo(new byte[] { 255 }));
        }

        private static Number WithValue(Variant value, bool littleEndian = true)
        {
            return new Number("value")
            {
                length = 64,
                LittleEndian = littleEndian,
                MutatedValue = value,
                mutationFlags = MutateOverride.TypeTransform
            };
        }

        [Test]
        public void ReadsCurrentValueAndNullableNumbers()
        {
            var number = new Number("value") { DefaultValue = new Variant(12) };
            Assert.That(number.Get<int>(), Is.EqualTo(12));
            number.MutatedValue = new Variant(42);
            Assert.That(number.Get<int?>(), Is.EqualTo(42));
            Assert.That(number.Get<Variant>(), Is.SameAs(number.InternalValue));
        }

        [TestCase("42", 42)]
        [TestCase(" 42 ", 42)]
        [TestCase("0x2a", 42)]
        [TestCase("+0X2A", 42)]
        [TestCase("-0x2a", -42)]
        public void ConvertsDecimalAndHexadecimalText(string text, int expected)
        {
            Assert.That(WithValue(new Variant(text)).Get<int>(), Is.EqualTo(expected));
        }

        [TestCase(2.9, 2)]
        [TestCase(-2.9, -2)]
        public void TruncatesFractionalValues(double value, int expected)
        {
            Assert.That(WithValue(new Variant(value)).Get<int>(), Is.EqualTo(expected));
        }

        [TestCase("true", true)]
        [TestCase("False", false)]
        [TestCase("0", false)]
        [TestCase("-2", true)]
        public void ConvertsBooleanValues(string value, bool expected)
        {
            Assert.That(WithValue(new Variant(value)).Get<bool>(), Is.EqualTo(expected));
        }

        [TestCase("data")]
        [TestCase("42")]
        [TestCase("0x2a")]
        public void ConvertsEnums(string value)
        {
            Assert.That(WithValue(new Variant(value)).Get<PacketKind>(), Is.EqualTo(PacketKind.Data));
        }

        [Test]
        public void ConvertsNumbersWithoutLosingUnsignedRange()
        {
            Assert.That(WithValue(new Variant(ulong.MaxValue)).Get<ulong>(), Is.EqualTo(ulong.MaxValue));
            Assert.That(WithValue(new Variant(long.MinValue)).Get<long>(), Is.EqualTo(long.MinValue));
            Assert.Throws<OverflowException>(() => WithValue(new Variant(256)).Get<byte>());
            Assert.Throws<OverflowException>(() => WithValue(new Variant(-1)).Get<uint>());
        }

        [Test]
        public void UsesInvariantCultureForNumericText()
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                Assert.That(WithValue(new Variant("12.5")).Get<double>(), Is.EqualTo(12.5));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [TestCase(true, 0x3412)]
        [TestCase(false, 0x1234)]
        public void ReadsBinaryIntegersInConfiguredByteOrder(bool littleEndian, int expected)
        {
            var number = WithValue(new Variant(new byte[] { 0x12, 0x34 }), littleEndian);
            Assert.That(number.Get<int>(), Is.EqualTo(expected));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SignExtendsBinaryIntegers(bool littleEndian)
        {
            var bytes = littleEndian ? new byte[] { 0xfe, 0xff } : new byte[] { 0xff, 0xfe };
            var number = WithValue(new Variant(bytes), littleEndian);
            Assert.That(number.Get<long>(), Is.EqualTo(-2));
            Assert.That(number.Get<ulong>(), Is.EqualTo(65534));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReadsIeee754BinaryValues(bool littleEndian)
        {
            var bytes = BitConverter.GetBytes(12.5);
            if (littleEndian != BitConverter.IsLittleEndian)
                System.Array.Reverse(bytes);
            Assert.That(WithValue(new Variant(bytes), littleEndian).Get<double>(), Is.EqualTo(12.5));
        }

        [Test]
        public void RejectsEmptyAndOversizedBinaryNumbers()
        {
            Assert.Throws<InvalidCastException>(() => WithValue(new Variant(new byte[0])).Get<int>());
            Assert.Throws<InvalidCastException>(() => WithValue(new Variant(new byte[9])).Get<long>());
            Assert.Throws<InvalidCastException>(() => WithValue(new Variant(new byte[3])).Get<float>());
        }

        [TestCase(true, new byte[] { 0x34, 0x12 })]
        [TestCase(false, new byte[] { 0x12, 0x34 })]
        public void SerializesNumberBytesWithModelWidthAndEndianness(bool littleEndian, byte[] expected)
        {
            var number = new Number("value")
            {
                length = 16, LittleEndian = littleEndian, DefaultValue = new Variant("0x1234")
            };
            Assert.That(number.Get<byte[]>(), Is.EqualTo(expected));
            Assert.That(number.Bytes(), Is.EqualTo(expected));
        }

        [Test]
        public void ReadsEncodedStringsAndCharacters()
        {
            var text = new DomString("text")
            {
                stringType = StringType.utf8, DefaultValue = new Variant("桃")
            };
            Assert.That(text.Get<string>(), Is.EqualTo("桃"));
            Assert.That(text.Get<byte[]>(), Is.EqualTo(new byte[] { 0xe6, 0xa1, 0x83 }));
            text.DefaultValue = new Variant("A");
            Assert.That(text.Get<char>(), Is.EqualTo('A'));
        }

        [Test]
        public void DecodesBinaryStringValuesWithElementEncoding()
        {
            var text = new DomString("text")
            {
                stringType = StringType.utf8,
                MutatedValue = new Variant(new byte[] { 0xe6, 0xa1, 0x83 }),
                mutationFlags = MutateOverride.TypeTransform
            };
            Assert.That(text.Get<string>(), Is.EqualTo("桃"));
        }

        [Test]
        public void ReadsBlobBytesWithoutChangingStreamPosition()
        {
            var stream = new BitStream(new byte[] { 1, 2, 3 });
            var blob = new Blob("payload") { DefaultValue = new Variant(stream) };
            var internalStream = (BitwiseStream)blob.InternalValue;
            internalStream.PositionBits = 5;
            Assert.That(blob.Get<byte[]>(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(blob.Bytes(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(internalStream.PositionBits, Is.EqualTo(5));
            Assert.That(blob.Get<BitwiseStream>(), Is.SameAs(internalStream));
        }

        [TestCase("big", 0x1234)]
        [TestCase("little", 0x3412)]
        public void ReadsFlagsAsNumbersAndPreservesPosition(string endian, int expected)
        {
            var model = TestSupport.ParseModel("<Flags name='flags' size='16' endian='" + endian +
                "'><Flag name='value' position='0' size='16' value='" + expected + "'/></Flags>");
            var flags = (Flags)model[0];
            var stream = (BitwiseStream)flags.InternalValue;
            stream.PositionBits = 3;
            Assert.That(flags.Get<int>(), Is.EqualTo(expected));
            Assert.That(stream.PositionBits, Is.EqualTo(3));
            Assert.That(flags[0].Get<int>(), Is.EqualTo(expected));
        }

        [Test]
        public void RejectsIncompatibleElementAndRequestedTypes()
        {
            Assert.Throws<ArgumentNullException>(() => ((DataElement)null).Get<int>());
            Assert.Throws<InvalidCastException>(() => new Blob("blob").Get<int>());
            Assert.Throws<InvalidCastException>(() => new Number("number").Get<string>());
            Assert.Throws<InvalidCastException>(() => new DomString("text").Get<int>());
            Assert.Throws<NotSupportedException>(() => new Number("number").Get<DateTime>());
            Assert.Throws<FormatException>(() => WithValue(new Variant("invalid")).Get<int>());
        }

        [Test]
        public void BytesSupportsContainersAndAsciiStrings()
        {
            var model = TestSupport.ParseModel("<Number size='8' value='1'/><String value='AB'/>");
            Assert.That(model.Bytes(), Is.EqualTo(new byte[] { 1, 65, 66 }));
            Assert.That(model[1].Bytes(), Is.EqualTo(new byte[] { 65, 66 }));
        }

        [Test]
        public void MatchesPathRequiresOptionalAncestorsButAllowsAbsentTarget()
        {
            var model = new DataModel("Root");
            var outer = new Peach.LLM.Core.Dom.Optional("outer");
            var inner = new Peach.LLM.Core.Dom.Optional("inner");
            var value = new Number("value");
            model.Add(outer);
            outer.Add(inner);
            inner.Add(value);

            outer.Exists = false;
            inner.Exists = true;
            Assert.That(outer.MatchesPath("Root.outer"), Is.True);
            Assert.That(inner.MatchesPath("Root.outer.inner"), Is.False);
            Assert.That(value.MatchesPath("Root.outer.inner.value"), Is.False);

            outer.Exists = true;
            inner.Exists = false;
            Assert.That(inner.MatchesPath("Root.outer.inner"), Is.True);
            Assert.That(value.MatchesPath("Root.outer.inner.value"), Is.False);

            inner.Exists = true;
            Assert.That(value.MatchesPath("Root.outer.inner.value"), Is.True);
        }

        [Test]
        public void MatchesRootedPathsAndExpandedNestedArrays()
        {
            var model = new DataModel("Root");
            var items = new DomArray("items") { OriginalElement = new Block("items") };
            model.Add(items);
            var item = new Block("items_12");
            items.Add(item);
            var cells = new DomArray("cells") { OriginalElement = new Number("cells") };
            item.Add(cells);
            var cell = new Number("cells_3");
            cells.Add(cell);

            Assert.That(model.MatchesPath("Root"), Is.True);
            Assert.That(items.MatchesPath("Root.items"), Is.True);
            Assert.That(item.MatchesPath("Root.items[]"), Is.True);
            Assert.That(cell.MatchesPath("Root.items[].cells[]"), Is.True);
            Assert.That(cell.MatchesPath("Root.items.items_12.cells.cells_3"), Is.True);
            Assert.That(cell.MatchesPath("items[].cells[]"), Is.False);
            Assert.That(cell.MatchesPath("root.items[].cells[]"), Is.False);
            Assert.That(items.OriginalElement.MatchesPath("Root.items[]"), Is.False);
        }

        [TestCase("items_")]
        [TestCase("items_-1")]
        [TestCase("items_1x")]
        [TestCase("items_١")]
        [TestCase("other_0")]
        public void RejectsInvalidExpandedItemNames(string name)
        {
            var model = new DataModel("Root");
            var items = new DomArray("items") { OriginalElement = new Block("items") };
            model.Add(items);
            var item = new Block(name);
            items.Add(item);
            Assert.That(item.MatchesPath("Root.items[]"), Is.False);
        }

        [Test]
        public void RequiresArrayParentForWildcard()
        {
            var model = new DataModel("Root");
            var items = new Block("items");
            var item = new Block("items_0");
            model.Add(items);
            items.Add(item);
            Assert.That(item.MatchesPath("Root.items[]"), Is.False);
        }

        [Test]
        public void TreatsUnicodeAndRegexCharactersLiterally()
        {
            var model = new DataModel("根");
            var child = new Number("字段+$");
            model.Add(child);
            Assert.That(child.MatchesPath("根.字段+$"), Is.True);
            Assert.That(child.MatchesPath("根.字段"), Is.False);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(".Root")]
        [TestCase("Root.")]
        [TestCase("Root..field")]
        [TestCase("Root[]")]
        [TestCase("Root/field")]
        [TestCase("Root\\field")]
        [TestCase("Root.[0]")]
        [TestCase("Root.field[1]")]
        public void InvalidPathsReturnFalse(string path)
        {
            Assert.That(new DataModel("Root").MatchesPath(path), Is.False);
            Assert.That(((DataElement)null).MatchesPath(path), Is.False);
        }
    }
}
