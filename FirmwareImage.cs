using System;
using System.IO;
using System.Text;

namespace BLDC_Demo
{
    public enum FirmwareTarget { Unknown = 0, Esp32 = 1, Stm32 = 2 }

    // ────────────────────────────────────────────────────────────
    //  A firmware .bin loaded from disk, with its identity block.
    //
    //  Every card firmware contains a 32-byte block (tect_fw_info.h in the
    //  ESP32 project, fw_info in BLDC_V2 main.c):
    //    "TECTFWI1" | target u8 | hw_rev u8 | device_id u16 | fw_version u16 |
    //    protocol u8 | reserved u8 | name[12] | tail u32 = 0xC0DEF00D
    //  target 1 = ESP32 card firmware, 2 = STM32 motor controller.
    // ────────────────────────────────────────────────────────────
    public sealed class FirmwareImage
    {
        public const int Esp32MaxSize = 0x160000;   // smaller OTA slot (partitions.csv)
        public const int Stm32MaxSize = 55296;      // 0x08002000 .. 0x0800F7FF
        private const uint Stm32AppBase = 0x08002000;
        private const uint Stm32InfoAddr = 0x0800F800;
        private const uint FwInfoTail = 0xC0DEF00D;

        public string Path { get; private set; }
        public byte[] Data { get; private set; }
        public uint Crc32 { get; private set; }

        public bool HasInfo { get; private set; }
        public FirmwareTarget Target { get; private set; }
        public int HwRev { get; private set; }
        public int DeviceId { get; private set; }
        public int FwVersion { get; private set; }
        public int Protocol { get; private set; }
        public string Name { get; private set; } = string.Empty;

        public string FileName => System.IO.Path.GetFileName(Path);

        public static FirmwareImage Load(string path)
        {
            var img = new FirmwareImage { Path = path, Data = File.ReadAllBytes(path) };
            img.Crc32 = Crc32Calc.Compute(img.Data);
            img.FindInfo();
            return img;
        }

        private void FindInfo()
        {
            byte[] magic = Encoding.ASCII.GetBytes("TECTFWI1");
            for (int i = 0; i + 32 <= Data.Length; i++)
            {
                if (Data[i] != magic[0]) continue;
                bool match = true;
                for (int k = 1; k < 8 && match; k++) match = Data[i + k] == magic[k];
                if (!match) continue;
                if (BitConverter.ToUInt32(Data, i + 28) != FwInfoTail) continue;
                int target = Data[i + 8];
                if (target != 1 && target != 2) continue;

                HasInfo = true;
                Target = (FirmwareTarget)target;
                HwRev = Data[i + 9];
                DeviceId = BitConverter.ToUInt16(Data, i + 10);
                FwVersion = BitConverter.ToUInt16(Data, i + 12);
                Protocol = Data[i + 14];
                Name = Encoding.ASCII.GetString(Data, i + 16, 12).TrimEnd('\0');
                return;
            }
        }

        public string TargetText =>
            Target == FirmwareTarget.Esp32 ? "ESP32 (network card)" :
            Target == FirmwareTarget.Stm32 ? "STM32 (motor controller)" : "unknown";

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"File      : {FileName}");
            sb.AppendLine($"Size      : {Data.Length:N0} bytes");
            sb.AppendLine($"CRC-32    : {Crc32:X8}");
            if (HasInfo)
            {
                sb.AppendLine($"Firmware  : {TargetText}  \"{Name}\"  version {FwVersion}");
                sb.AppendLine($"For       : device {DeviceId}, hardware V{HwRev}" +
                              (Target == FirmwareTarget.Stm32 ? $", protocol v{Protocol}" : ""));
            }
            return sb.ToString().TrimEnd();
        }

        // File-level checks. null = OK, otherwise the reason it cannot be used.
        public string Validate()
        {
            if (!HasInfo)
                return "No firmware identity block in this file. It is not a card firmware, " +
                       "or it was built before firmware identity was added - rebuild it.";

            if (Target == FirmwareTarget.Esp32)
            {
                if (Data.Length < 64 || Data[0] != 0xE9)
                    return "Not an ESP32 app image (use build\\Tect_conveyor.bin).";
                if (Data.Length > Esp32MaxSize)
                    return $"ESP32 image is {Data.Length:N0} bytes, the slot holds {Esp32MaxSize:N0}.";
            }
            else
            {
                if (Data.Length < 8 || Data.Length > Stm32MaxSize)
                    return $"STM32 image must be 8 .. {Stm32MaxSize:N0} bytes (this one: {Data.Length:N0}).";
                uint sp = BitConverter.ToUInt32(Data, 0), pc = BitConverter.ToUInt32(Data, 4);
                if (sp < 0x20000000 || sp > 0x20002000)
                    return "Not a STM32 app image (stack pointer not in RAM).";
                if (pc < Stm32AppBase || pc >= Stm32InfoAddr || (pc & 1) == 0)
                    return "STM32 app is not linked for 0x08002000 (built with the old linker script?).";
            }
            return null;
        }
    }

    // Standard CRC-32 (zlib / IEEE), same as the card firmware.
    public static class Crc32Calc
    {
        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }

        public static uint Compute(byte[] data)
        {
            uint crc = 0xFFFFFFFFu;
            foreach (byte b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return ~crc;
        }
    }
}
