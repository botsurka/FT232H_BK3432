using System.Text;
using FTD2XX_NET;

namespace FT232H_BK3432;

/**
 * FT232H-based programmer for Beken BK3432 BLE chip.
 * - Switch chip to Program Mode via SPI
 * - Read raw data
 * - Erase chip
 * - Read/write firmware file
 * - Non-destructive removal of read protection
 * - Direct communication with MFC (Memory Flash Controller) layer. Read/write its registers
 *
 * Written by Bot Surka, 2026
 * bot.surka@gmail.com
 */
internal class Program
{
    /*
     * FT232H to BK3432 Pin assignment
     * AD0 -> P06 - CLK
     * AD1 -> P04 - MOSI
     * AD2 -> P05 - MISO
     * AD3 -> P07 - CS (SS, NSS)
     * AD4 -> RSTN - RESET
     */
    // MPSSE commands
    private const byte FtdiSetPins = 0x80;
    private const byte FtdiSendImmediate = 0x87;
    private const byte FtdiClockNoData = 0x8F;
    private const byte FtdiWriteNoRead = 0x11;
    private const byte FtdiWriteAndRead = 0x31;
    private const byte FtdiRead = 0x24; // // 0x20 Read bytes by rising edge, 0x24 - by falling edge)

    // Pin directions (D0-CLK output, D1-MOSI output, D2-MISO input, D3-CS output, D4-RESET output)
    // 1 = Output, 0 = Input. Bits: D7 D6 D5 D4 D3 D2 D1 D0 -> 0 0 0 1 1 0 1 1 = 0x1B
    private const byte PinDirections = 0x1B;

    // Initial pins state: CS = 1 (HIGH), RESET = 1 (HIGH), other pins = 0 -> 0x18
    // 0001 1000
    private const byte CS_HIGH_RES_HIGH = 0x18;
    private const byte CS_HIGH_RES_LOW = 0x08;
    private const byte CS_LOW_RES_HIGH = 0x10;
    private const byte CS_LOW_RES_LOW = 0x00;

    private const byte MODE_WRITE = 0x21; // write to Flash instruction code
    private const byte MODE_READ = 0x22; // read from Flash instruction code
    private const byte MODE_READ_REGISTER = 0x32;
    private const byte MODE_WRITE_REGISTER = 0x31;
    private const byte MODE_ERASE_SECTOR = 0x23;
    private const byte MODE_ERASE_BLOCK = 0x24;
    private const byte MODE_ERASE_CHIP = 0x25;
    private const byte REGISTER_00 = 0x00;
    private const byte REGISTER_01 = 0x01;
    private const byte REGISTER_02 = 0x02;
    private const byte REGISTER_03 = 0x03;

    private const byte MAIN_SPACE = 0x00;
    private const byte NVR_SPACE = 0x10;
    private const byte RDN_SPACE = 0x20;
    private const byte UNLOCKED_MAIN_SPACE = 0x30;
    private const byte STRANGE_SPACE = 0x01;

    private const byte DATA_A5 = 0xA5;
    private const byte DATA_C3 = 0xC3;

    private const double FREQUENCY_HIGH = 600_000; //1_000_000; // Hz // 1_200_000
    private const double FREQUENCY_LOW = 600_000; // Hz

    private static FTDI? Device;
    private static double CurrentFrequency;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (!InitFT232H())
        {
            if (!Console.IsInputRedirected)
            {
                Console.WriteLine("Press any key to continue...");
                try
                {
                    Console.ReadKey(true);
                }
                catch (InvalidOperationException)
                {
                }
            }

            return 1;
        }

        var filePath = string.Empty;
        var isWriteMode = false;
        var macAddressStr = string.Empty;

        // 1. Autonomous work detection. Parse CLI arguments
        for (var i = 0; i < args.Length; i++)
            if (args[i].Equals("-write", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                isWriteMode = true;
                filePath = args[i + 1];
                i++;
            }
            else if (args[i].Equals("-mac", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                macAddressStr = args[i + 1];
                i++;
            }

        // 2. Autonomous mode
        if (isWriteMode && !string.IsNullOrEmpty(filePath))
        {
            Console.WriteLine("[Flasher] Start flashing...");
            Console.WriteLine($"[Flasher] Target file: {filePath}");

            if (!File.Exists(filePath))
            {
                Console.WriteLine($"[Flasher] File not found");
                return 1;
            }

            // Parse MAC-address, if provided
            byte[] macBytes = [];
            if (!string.IsNullOrEmpty(macAddressStr))
                try
                {
                    var hex = macAddressStr.Replace(":", "").Replace("-", "");
                    if (hex.Length != 12) throw new ArgumentException("MAC-address has wrong size.");

                    macBytes = new byte[6];
                    for (var i = 0; i < 6; i++) macBytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);

                    Console.WriteLine($"[Flasher] Provided MAC-address: {macAddressStr}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Flasher] MAC-address has wrong format: {ex.Message}");
                    return 1;
                }

            if (!PrepareFT232H())
                return 1;
            var writeSuccess = WriteFromFile(filePath, macBytes, false);
            DisableFT232H();
            //Device?.Close();

            if (writeSuccess)
            {
                Console.WriteLine("[Flasher] Write successful!");
                return 0;
            }

            Console.WriteLine("[Flasher] Write failed");
            return 2;
        }

        // 3. Interactive mode
        if (PrepareFT232H())
        {
            PrintMenu();
            DisableFT232H();
        }

        //Device?.Close();
        return 0;
    }

    private static void PrintMenu()
    {
        var isStopped = false;
        while (true)
        {
            Console.Clear();
            Console.WriteLine("BK3432 Flash tool");
            Console.WriteLine("[0] Remove Read Protection");
            Console.WriteLine("[1] Read to screen");
            Console.WriteLine("[2] Read to file");
            Console.WriteLine("[3] Write from file");
            Console.WriteLine("[4] Erase sector(s)");
            Console.WriteLine("[5] Erase chip");
            Console.WriteLine("[6] Direct communication");
            Console.WriteLine("[7] Verify from file");
            Console.WriteLine("[8] Reset BK3432");
            Console.WriteLine("[9] Exit");
            Console.Write("> ");
            var input = Console.ReadLine()?.Trim() ?? "";
            switch (input)
            {
                case "0":
                {
                    Console.WriteLine("Remove Read Protection");
                    RemoveReadProtection();
                    Console.WriteLine("Press any key to continue");
                    Console.ReadKey();
                    break;
                }
                case "1":
                {
                    Console.WriteLine("Read to screen");
                    Console.Write("Start address (hex):  ");
                    input = Console.ReadLine()?.Trim() ?? "";
                    if (!ConvertHexStringToUint(input, out var startAddress)) break;

                    Console.Write("Length (hex):  ");
                    input = Console.ReadLine()?.Trim() ?? "";
                    if (!ConvertHexStringToUint(input, out var length)) break;

                    var byteArray = ReadData(startAddress, length);
                    PrintByteArray(startAddress, byteArray, 0, 8, byteArray.Length / 4, true);
                    Console.WriteLine("Press any key to continue");
                    Console.ReadKey();
                    break;
                }

                case "2":
                {
                    ReadToFile("bk3432_tmp.bin");
                    Console.WriteLine("Press any key to continue");
                    Console.ReadKey();
                    break;
                }

                case "3":
                {
                    Console.Write("You are about to delete all data! Type 'Y' to continue: ");
                    var confirm = Console.ReadLine()?.Trim() ?? "";
                    if (confirm == "Y")
                    {
                        WriteFromFile("bk3432.bin", [], true);
                        Console.WriteLine("Done");
                        Console.ReadKey();
                    }

                    break;
                }

                case "5":
                {
                    Console.Write("You are about to delete all data! Type 'Y' to continue: ");
                    var confirm = Console.ReadLine()?.Trim() ?? "";
                    if (confirm == "Y")
                    {
                        EraseChip(false);
                        Console.WriteLine("Done");
                        Console.ReadKey();
                    }

                    break;
                }

                case "6":
                {
                    DirectCommunication();
                    break;
                }

                case "8":
                    ResetBK3432();
                    break;

                case "9":
                    isStopped = true;
                    break;
            }

            if (isStopped)
                break;
        }
    }

    private static void DirectCommunication()
    {
        Console.Clear();
        Console.WriteLine(
            "SPI direct communication mode. Enter HEX commands here (ie: 31 01 10 will select NVR SPACE).");
        Console.WriteLine("Enter Q for quit to main menu");

        while (true)
        {
            Console.Write("> ");
            var input = Console.ReadLine()?.Trim() ?? "";

            if (string.Equals(input, "Q", StringComparison.OrdinalIgnoreCase)) break;

            if (string.IsNullOrEmpty(input)) continue;

            try
            {
                var byteData = ConvertHexStringToByteArray(input);
                var response = TransferSPI(byteData);
                PrintByteArray(0, response, 0, 32, response.Length, false);
            }
            catch (FormatException)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("Error: Invalid HEX format. Use symbols 0-9, A-F only.");
                Console.ResetColor();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error transfer: {ex.Message}");
            }
        }
    }

    private static bool ConvertHexStringToUint(string hex, out uint result)
    {
        result = 0;
        hex = hex.Replace(" ", "");
        var size = Math.Min(hex.Length, 8);
        for (var i = 0; i < size; i++)
            try
            {
                var halfByte = Convert.ToByte(hex.Substring(hex.Length - 1 - i, 1), 16);
                var tmp = (uint)halfByte << (i * 4);
                result |= tmp;
            }
            catch (Exception)
            {
                Console.WriteLine("Unsupported format. Press any key to exit.");
                Console.ReadKey(true);
                return false;
            }

        return true;
    }

    private static byte[] ConvertHexStringToByteArray(string hex)
    {
        // Remove spaces in "AC 53 00 00"-like string
        hex = hex.Replace(" ", "");

        if (hex.Length % 2 != 0)
            throw new FormatException("HEX-line size must be even");

        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < hex.Length; i += 2) bytes[i / 2] = Convert.ToByte(hex.Substring(i, 2), 16);

        return bytes;
    }

    private static byte[] ReadData(uint startAddress, uint size)
    {
        var available = 0u;
        Device?.GetRxBytesAvailable(ref available);
        if (available > 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"Warning! RX buffer not empty. {available} unfetched bytes available. Purge...");
            Console.ResetColor();
            Device?.Purge(FTDI.FT_PURGE.FT_PURGE_RX);
        }

        Device?.GetTxBytesWaiting(ref available);
        if (available > 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"Warning! TX buffer not empty. {available} bytes available. Purge...");
            Console.ResetColor();
            Device?.Purge(FTDI.FT_PURGE.FT_PURGE_TX);
        }

        // Remove first bit glitch. Uncomment if you encounter a problem
        // ReadWord(0);

        // (CS 3 + WriteNoRead 3 + ADDR 3 + Read 3 + CS 3) * size, SendImmediate 1
        var ftdiCmdBufferSize = (3 + 3 + 3 + 3 + 3) * size + 1;
        var ftdiCmdBuffer = new byte[ftdiCmdBufferSize];
        var ftdiCmdBufferIndex = 0;
        var endAddress = startAddress + size;
        var currentAddress = startAddress;
        while (currentAddress < endAddress)
        {
            SetPinsS3(CS_LOW_RES_HIGH, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
            WriteNoReadS3(3, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = MODE_READ;
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = (byte)((currentAddress >> 8) & 0xFF);
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = (byte)((currentAddress >> 0) & 0xFF);
            ReadS3(4, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
            SetPinsS3(CS_HIGH_RES_HIGH, ftdiCmdBuffer, ref ftdiCmdBufferIndex);

            currentAddress++;
        }

        SendImmediateS1(ftdiCmdBuffer, ref ftdiCmdBufferIndex);

        SendFtdiCmd(ftdiCmdBuffer, ftdiCmdBufferIndex);

        // Read the answer
        const uint wordSize = 4;
        uint bytesRead = 0;
        var bufferWord = new byte[wordSize];

        var numBytesToRead = size * wordSize;
        var bufferIn = new byte[numBytesToRead];
        uint bufferInIndex = 0;

        while (bufferInIndex < numBytesToRead)
        {
            // Wait FTDI RX buffer to fill
            uint currentRead = 0;
            while (bytesRead < wordSize)
            {
                Device?.Read(bufferWord, wordSize - bytesRead, ref currentRead);
                bytesRead += currentRead;
            }

            bytesRead = 0;
            Array.Reverse(bufferWord);
            Array.Copy(bufferWord, 0, bufferIn, bufferInIndex, wordSize);
            bufferInIndex += wordSize;
        }

        return bufferIn;
    }

    /// <summary>
    /// </summary>
    /// <param name="startAddress">Start address</param>
    /// <param name="byteArray">Source bytes buffer</param>
    /// <param name="offset">byteArray offset in data unit (words or bytes)</param>
    /// <param name="dataPerLine">Number of data units per console line; 16, 32, etc</param>
    /// <param name="length">Total data units to display</param>
    /// <param name="dataIsWord">true - Data unit is 32-bit word, byte overwise</param>
    private static void PrintByteArray(uint startAddress, byte[] byteArray, int offset, int dataPerLine, int length,
        bool dataIsWord)
    {
        if (dataPerLine <= 0 || length <= 0)
            return;

        var bytesPerElement = dataIsWord ? 4 : 1;
        var baseByteOffset = offset * bytesPerElement;
        var currentAddr = startAddress;
        var itemsProcessed = 0;

        while (itemsProcessed < length)
        {
            Console.Write($"{currentAddr:X8}: ");
            var chunkItems = Math.Min(dataPerLine, length - itemsProcessed);
            var chunkBytes = chunkItems * bytesPerElement;
            var rowByteStart = baseByteOffset + itemsProcessed * bytesPerElement;
            for (var j = 0; j < chunkBytes; j++)
            {
                var value = byteArray[rowByteStart + j];
                Console.Write($"{value:X2} ");
            }

            if (chunkItems < dataPerLine)
            {
                var missingItems = dataPerLine - chunkItems;
                var missingBytes = missingItems * bytesPerElement;
                for (var j = 0; j < missingBytes; j++) Console.Write("   ");
            }

            Console.Write(" ");

            for (var j = 0; j < chunkBytes; j++)
            {
                var value = byteArray[rowByteStart + j];

                if (value < 0x20 || value > 0x7E)
                    Console.Write(".");
                else
                    Console.Write((char)value);
            }

            Console.WriteLine();

            currentAddr += (uint)chunkItems;
            itemsProcessed += chunkItems;
        }
    }


    private static void ReadToFile(string filename)
    {
        uint size = 0xA000;
        var endAddr = size;

        Console.WriteLine($"Read from flash to file: {filename}");
        Console.WriteLine($"Size: {size} words. Address band: 0x0000 - 0x{endAddr:X4}");

        using (var file = new FileStream(filename, FileMode.Create, FileAccess.Write))
        {
            var byteArray = new byte[4];
            var currentAddress = 0x0000u;

            while (currentAddress < endAddr)
            {
                var response = ReadWord(currentAddress);
                byteArray[0] = response[3];
                byteArray[1] = response[2];
                byteArray[2] = response[1];
                byteArray[3] = response[0];

                file.Write(byteArray, 0, 4);
                currentAddress++;

                // Update progress every 4096 words
                if (currentAddress % 4096 == 0) Console.Write(".");
            }
        }

        Console.WriteLine("\nRead complete. File saved.");
    }

    private static bool WriteFromFile(string filename, byte[] macBytes, bool doVerify)
    {
        Console.WriteLine("Write Chip");
        byte[] fileData;
        try
        {
            fileData = File.ReadAllBytes(filename);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error opening file: {ex.Message}");
            return false;
        }

        var totalWords = (uint)fileData.Length / 4;
        var endAddr = totalWords;
        var currentAddress = 0x0000u;
        uint bufferDataIndex = 0;
        uint chunkSize = 4096;

        double progress = 0;
        var progressStep = 256; // Progress step

        EraseChip(false);
        while (currentAddress < endAddr)
        {
            var isVerifyOk = WriteData(fileData, bufferDataIndex, currentAddress, totalWords, chunkSize, true,
                out var wordsWritten);
            if (!isVerifyOk)
                return false;
            currentAddress += wordsWritten;
            bufferDataIndex += wordsWritten * 4;

            if (currentAddress > progress)
            {
                progress += progressStep;
                ShowProgress(currentAddress, totalWords);
            }
        }

        ShowProgress(totalWords, totalWords);
        Console.WriteLine("");
        if (macBytes.Length == 6)
        {
            Console.WriteLine("[Flasher] Calculate CRC32 and write MAC address...");

            // Mini buffer 4 words size (0x9FFC, 0x9FFD, 0x9FFE, 0x9FFF) -> 16 bytes
            var finalBlock = new byte[16];
            Array.Fill(finalBlock, (byte)0xFF); // By default 0xFF

            // 1. Write MAC address
            finalBlock[0] = macBytes[0];
            finalBlock[1] = macBytes[1];
            finalBlock[2] = macBytes[2];
            finalBlock[3] = macBytes[3];
            finalBlock[4] = macBytes[4];
            finalBlock[5] = macBytes[5];

            // 2. Calculate CRC32 from 0x0000 till 0x9FFE, include MAC
            // Field of interest: file + 0xFF-fill + MAC
            var crcBuffer = new byte[0x9FFE * 4]; // 163832 bytes total
            Array.Fill(crcBuffer, (byte)0xFF); // By default 0xFF

            // Copy file to head
            Array.Copy(fileData, 0, crcBuffer, 0, fileData.Length);
            // Copy MAC to its place (0x9FFC)
            Array.Copy(finalBlock, 0, crcBuffer, 0x9FFC, 8);

            // Calculate CRC32
            var crc32Value = Crc32.Compute(crcBuffer, crcBuffer.Length);
            finalBlock[8] = (byte)(crc32Value & 0xFF);
            finalBlock[9] = (byte)((crc32Value >> 8) & 0xFF);
            finalBlock[10] = (byte)((crc32Value >> 16) & 0xFF);
            finalBlock[11] = (byte)((crc32Value >> 24) & 0xFF);
            //finalBlock[12] = 0x00; // Read protection

            WriteData(finalBlock, 0, 0x9FFC, 4, chunkSize, false, out _);
            Console.WriteLine($"[Flasher] MAC at 0x9FFC. CRC32: 0x{crc32Value:X8}");
        }

        ResetBK3432();

        return true;
    }

    private static bool WriteData(
        byte[] data, uint firstDataByteIndex, uint startAddress, uint wordsToWrite, uint chunkSize, bool doVerify,
        out uint wordsWritten)
    {
        var dataByteIndex = firstDataByteIndex;
        wordsWritten = 0;
        var dataWordRest = (data.Length - dataByteIndex) / 4;
        if (dataWordRest <= 0)
            return true;

        if (dataWordRest < wordsToWrite)
            wordsToWrite = (uint)dataWordRest;

        chunkSize = Math.Min(chunkSize, wordsToWrite);
        var currentAddress = startAddress;
        // UnlockFlash 24, (CS 3, WriteNoRead 3, CMD_WRITE 1 + ADDR 2 + WORD 4, CS 3) * chunkSize
        // LockFlash 12, SendImmediate 1
        var ftdiCmdBufferSize = 24 + (3 + 3 + 7 + 3) * chunkSize + 24 + 1;
        var ftdiCmdBuffer = new byte[ftdiCmdBufferSize];
        var ftdiCmdBufferIndex = 0;

        UnlockFlashS24(ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        var numWords = chunkSize;
        while (numWords-- > 0)
        {
            SetPinsS3(CS_LOW_RES_HIGH, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
            WriteNoReadS3(7, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = MODE_WRITE;
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = (byte)((currentAddress >> 8) & 0xFF);
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = (byte)(currentAddress & 0xFF);
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = data[dataByteIndex + 3];
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = data[dataByteIndex + 2];
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = data[dataByteIndex + 1];
            ftdiCmdBuffer[ftdiCmdBufferIndex++] = data[dataByteIndex + 0];
            SetPinsS3(CS_HIGH_RES_HIGH, ftdiCmdBuffer, ref ftdiCmdBufferIndex);

            currentAddress++;
            wordsWritten++;
            dataByteIndex += 4;
        }

        LockFlashS24(ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        SendImmediateS1(ftdiCmdBuffer, ref ftdiCmdBufferIndex);

        SendFtdiCmd(ftdiCmdBuffer, ftdiCmdBufferIndex);

        if (!doVerify)
            return true;

        Thread.Sleep(10);

        var readBackData = ReadData(startAddress, chunkSize);
        dataByteIndex = firstDataByteIndex;
        for (var i = 0; i < chunkSize; i++)
            if (readBackData[i] != data[dataByteIndex + i])
            {
                var addressError = (dataByteIndex + i) / 4;
                Console.WriteLine(
                    $"[Flasher] Verify error at 0x{addressError:X8}. Expect 0x{data[dataByteIndex + i]:X2}," +
                    $" got 0x{readBackData[i]:X2}");
                return false;
            }

        return true;
    }

    private static bool EraseChip(bool doVerify)
    {
        var ftdiCmdBufferIndex = 0;
        var ftdiCmdBuffer = new byte[12 + 24 + 3 + 3 + 1 + 3 + 1];
        SelectMainSpaceS12(ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        UnlockFlashS24(ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        SetPinsS3(CS_LOW_RES_HIGH, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        WriteNoReadS3(1, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        ftdiCmdBuffer[ftdiCmdBufferIndex++] = MODE_ERASE_CHIP;
        SetPinsS3(CS_HIGH_RES_HIGH, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        SendImmediateS1(ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        SendFtdiCmd(ftdiCmdBuffer, ftdiCmdBufferIndex);

        Thread.Sleep(100);

        ftdiCmdBufferIndex = 0;
        LockFlashS24(ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        SendImmediateS1(ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        SendFtdiCmd(ftdiCmdBuffer, ftdiCmdBufferIndex);
        if (doVerify)
            return VerifyBlank();
        return true;
    }

    private static bool VerifyBlank()
    {
        Console.WriteLine("Verify blank");

        var size = 0xA000;
        var endAddr = (uint)size;
        uint currentAddr = 0;
        double progress = 0;
        var progressStep = size / 20.0;

        while (currentAddr < endAddr)
        {
            var data = ReadWord(currentAddr);
            var result = (uint)((data[3] << 24) | (data[2] << 16) | (data[1] << 8) | data[0]);

            if (result != 0xFFFFFFFF)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine(
                    $"\nErase error! Address 0x{currentAddr:X4} contains: 0x{result:X8}");
                Console.ResetColor();
                return false;
            }

            currentAddr++;
            if (currentAddr > progress)
            {
                progress += progressStep;
                ShowProgress(currentAddr, (uint)size);
            }
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\nVerify blank OK.");
        Console.ResetColor();
        return true;
    }

    private static void SelectMainSpaceS12(byte[] buffer, ref int bufferIndex)
    {
        SetPinsS3(CS_LOW_RES_HIGH, buffer, ref bufferIndex);
        WriteNoReadS3(3, buffer, ref bufferIndex);
        buffer[bufferIndex++] = MODE_WRITE_REGISTER;
        buffer[bufferIndex++] = REGISTER_01;
        buffer[bufferIndex++] = MAIN_SPACE;
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);
    }

    private static void RemoveReadProtection()
    {
        var ftdiCmdBufferIndex = 0;
        var ftdiCmdBuffer = new byte[3 + 3 + 3 + 3 + 1];

        SetPinsS3(CS_LOW_RES_HIGH, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        WriteNoReadS3(3, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        ftdiCmdBuffer[ftdiCmdBufferIndex++] = MODE_WRITE_REGISTER;
        ftdiCmdBuffer[ftdiCmdBufferIndex++] = REGISTER_01;
        ftdiCmdBuffer[ftdiCmdBufferIndex++] = UNLOCKED_MAIN_SPACE;
        SetPinsS3(CS_HIGH_RES_HIGH, ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        SendImmediateS1(ftdiCmdBuffer, ref ftdiCmdBufferIndex);
        SendFtdiCmd(ftdiCmdBuffer, ftdiCmdBufferIndex);
    }


    private static void UnlockFlashS24(byte[] buffer, ref int bufferIndex)
    {
        SetPinsS3(CS_LOW_RES_HIGH, buffer, ref bufferIndex);
        WriteNoReadS3(3, buffer, ref bufferIndex);
        buffer[bufferIndex++] = MODE_WRITE_REGISTER;
        buffer[bufferIndex++] = REGISTER_02;
        buffer[bufferIndex++] = DATA_A5;
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);

        SetPinsS3(CS_LOW_RES_HIGH, buffer, ref bufferIndex);
        WriteNoReadS3(3, buffer, ref bufferIndex);
        buffer[bufferIndex++] = MODE_WRITE_REGISTER;
        buffer[bufferIndex++] = REGISTER_03;
        buffer[bufferIndex++] = DATA_C3;
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);
    }

    private static void LockFlashS24(byte[] buffer, ref int bufferIndex)
    {
        SetPinsS3(CS_LOW_RES_HIGH, buffer, ref bufferIndex);
        WriteNoReadS3(3, buffer, ref bufferIndex);
        buffer[bufferIndex++] = MODE_WRITE_REGISTER;
        buffer[bufferIndex++] = REGISTER_02;
        buffer[bufferIndex++] = 0x00;
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);

        SetPinsS3(CS_LOW_RES_HIGH, buffer, ref bufferIndex);
        WriteNoReadS3(3, buffer, ref bufferIndex);
        buffer[bufferIndex++] = MODE_WRITE_REGISTER;
        buffer[bufferIndex++] = REGISTER_03;
        buffer[bufferIndex++] = 0x00;
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);
    }

    private static void ShowProgress(uint currentAddress, uint totalSize)
    {
        // Пример простой реализации вывода прогресса в консоль
        var percentage = (double)currentAddress / totalSize * 100.0;
        Console.Write($"\rProgress: {percentage:F1}% ({currentAddress}/{totalSize} words)");
    }

    private static bool InitFT232H()
    {
        Device = new FTDI();
        uint devCount = 0;
        var status = Device.GetNumberOfDevices(ref devCount);
        if (status != FTDI.FT_STATUS.FT_OK || devCount == 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[Flasher] FTDI devices not found.");
            Console.ResetColor();
            return false;
        }

        status = Device.OpenByIndex(0);
        if (status != FTDI.FT_STATUS.FT_OK)
        {
            Console.WriteLine($"[Flasher] Error opening device: {status}");
            return false;
        }

        ResetFT232H();
        return true;
    }

    private static bool PrepareFT232H()
    {
        var bufferSize = 2 + 3 + 3;
        var bufferIndex = 0;
        var buffer = new byte[bufferSize];
        buffer[bufferIndex++] = 0x85; // Disable Loopback
        buffer[bufferIndex++] = 0x8A; // Disable divisor by 5, so base frequency is 60 MHz
        SetFrequencyS3(FREQUENCY_HIGH, buffer, ref bufferIndex);
        // Lower RESET, CS still HIGH
        SetPinsS3(CS_HIGH_RES_LOW, buffer, ref bufferIndex);
        SendFtdiCmd(buffer, bufferIndex);

        Thread.Sleep(10);

        bufferIndex = 0;
        // Rise RESET, CS still HIGH
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);
        SetPauseS3(38e-3, buffer, ref bufferIndex);
        SendFtdiCmd(buffer, bufferIndex);

        Console.WriteLine("[Flasher] Try to switch MCU to SPI mode...");
        var result = EnterSpiMode();
        if (!result)
            Console.WriteLine("[Flasher] Failed. Check connection.");
        return result;
    }

    private static void ResetFT232H()
    {
        // Reset and basic setup FT232H
        Device?.ResetDevice();
        Device?.SetTimeouts(1000, 1000);
        Device?.SetLatency(1);

        // Turn on MPSSE mode
        Device?.SetBitMode(0x00, FTDI.FT_BIT_MODES.FT_BIT_MODE_MPSSE);
        Thread.Sleep(50);
    }

    private static void DisableFT232H()
    {
        Device?.SetBitMode(0x00, FTDI.FT_BIT_MODES.FT_BIT_MODE_MPSSE);
        var readHeader = new byte[]
        {
            FtdiSetPins, 0x00, 0x00 // All pins as INPUT
        };
        uint bytesWritten = 0;
        Device?.Write(readHeader, readHeader.Length, ref bytesWritten);
    }

    private static void ResetBK3432()
    {
        var buffer = new byte[3];
        var bufferIndex = 0;
        // Lower RESET. CS HIGH
        SetPinsS3(CS_HIGH_RES_LOW, buffer, ref bufferIndex);
        SendFtdiCmd(buffer, bufferIndex);
        Thread.Sleep(10);
        bufferIndex = 0;
        // Rise RESET. CS still HIGH
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);
        SendFtdiCmd(buffer, bufferIndex);
    }

    private static bool EnterSpiMode()
    {
        var buffer = new byte[3];
        var bufferIndex = 0;
        // Lower CS, RESET HIGH
        SetPinsS3(CS_LOW_RES_HIGH, buffer, ref bufferIndex);
        SendFtdiCmd(buffer, bufferIndex);

        byte[] spiModeCommand = [0xD2];
        const byte spiModeReply = 0x2D;
        var success = false;
        for (var i = 0; i < 200; i++)
        {
            var response = TransferSPI(spiModeCommand);
            if (response[0] == spiModeReply)
            {
                success = true;
                break;
            }
        }

        bufferIndex = 0;
        // Rise CS, RESET still HIGH
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);
        SendFtdiCmd(buffer, bufferIndex);
        return success;
    }

    private static void SetFrequencyS3(double value, byte[] buffer, ref int index)
    {
        CurrentFrequency = value;
        // Work on "value" MHz. Unstable read begin from 1.87 MHz
        // Setup clock frequency (Divisor for FT232H)
        // Frequency = 60 MHz / ((1 + Divisor) * 2).
        var divisor = (uint)(30e6 / value - 1);
        var byteLow = (byte)(divisor & 0xFF);
        var byteHigh = (byte)((divisor >> 8) & 0xFF);
        buffer[index++] = 0x86;
        buffer[index++] = byteLow;
        buffer[index++] = byteHigh;
    }

    private static void SetPinsS3(byte value, byte[] buffer, ref int index)
    {
        buffer[index++] = FtdiSetPins;
        buffer[index++] = value;
        buffer[index++] = PinDirections;
    }

    private static void SendImmediateS1(byte[] buffer, ref int index)
    {
        buffer[index++] = FtdiSendImmediate;
    }

    private static void WriteAndReadS3(uint size, byte[] buffer, ref int index)
    {
        size--;
        var byteLow = (byte)(size & 0xFF);
        var byteHigh = (byte)((size >> 8) & 0xFF);
        buffer[index++] = FtdiWriteAndRead;
        buffer[index++] = byteLow;
        buffer[index++] = byteHigh;
    }

    private static void WriteNoReadS3(uint size, byte[] buffer, ref int index)
    {
        size--;
        var byteLow = (byte)(size & 0xFF);
        var byteHigh = (byte)((size >> 8) & 0xFF);
        buffer[index++] = FtdiWriteNoRead;
        buffer[index++] = byteLow;
        buffer[index++] = byteHigh;
    }

    private static void ReadS3(uint size, byte[] buffer, ref int index)
    {
        size--;
        var byteLow = (byte)(size & 0xFF);
        var byteHigh = (byte)((size >> 8) & 0xFF);
        buffer[index++] = FtdiRead;
        buffer[index++] = byteLow;
        buffer[index++] = byteHigh;
    }

    private static void SetPauseS3(double value, byte[] buffer, ref int index)
    {
        var numBytes = (uint)(value * CurrentFrequency / 8) - 1; // Divide by 8; specify bytes, not clock cycles
        var byteLow = (byte)(numBytes & 0xFF);
        var byteHigh = (byte)((numBytes >> 8) & 0xFF);
        buffer[index++] = FtdiClockNoData;
        buffer[index++] = byteLow;
        buffer[index++] = byteHigh;
    }

    private static byte[] ReadWord(uint address)
    {
        // CS 3 + WriteNoRead 3 + MODE_READ 3 + Read 3 + CS 3 + SendImmediate 1
        var bufferSize = 3 + 3 + 3 + 3 + 3 + 1;
        var buffer = new byte[bufferSize];
        var bufferIndex = 0;
        SetPinsS3(CS_LOW_RES_HIGH, buffer, ref bufferIndex);
        //SetFrequencyS3(FREQUENCY_HIGH, buffer, ref bufferIndex); //
        WriteNoReadS3(3, buffer, ref bufferIndex);
        buffer[bufferIndex++] = MODE_READ;
        buffer[bufferIndex++] = (byte)((address >> 8) & 0xFF);
        buffer[bufferIndex++] = (byte)((address >> 0) & 0xFF);
        //SetFrequencyS3(FREQUENCY_LOW, buffer, ref bufferIndex);
        ReadS3(4, buffer, ref bufferIndex);
        //SetFrequencyS3(FREQUENCY_HIGH, buffer, ref bufferIndex);
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);
        SendImmediateS1(buffer, ref bufferIndex);

        SendFtdiCmd(buffer, bufferIndex);

        // Read answer
        var readBuf = new byte[4];
        uint totalRead = 0;
        var numBytesToRead = (uint)readBuf.Length;

        while (totalRead < numBytesToRead)
        {
            uint currentRead = 0;
            Device?.Read(readBuf, numBytesToRead - totalRead, ref currentRead);
            totalRead += currentRead;
        }

        return readBuf;
    }

    /// <summary>
    /// Full duplex raw data SPI exchange (Mode 0)
    /// </summary>
    /// <param name="data">raw data bytearray</param>
    /// <returns>read out data bytearray</returns>
    private static byte[] TransferSPI(byte[] data)
    {
        // CS 3 + WriteAndRead 3 + DATA Length + CS 3 + SendImmediate
        var bufferSize = 3 + 3 + data.Length + 3 + 1;
        var bufferIndex = 0;

        var buffer = new byte[bufferSize];
        SetPinsS3(CS_LOW_RES_HIGH, buffer, ref bufferIndex);
        WriteAndReadS3((uint)data.Length, buffer, ref bufferIndex);
        Array.Copy(data, 0, buffer, bufferIndex, data.Length);
        bufferIndex += data.Length;
        SetPinsS3(CS_HIGH_RES_HIGH, buffer, ref bufferIndex);
        SendImmediateS1(buffer, ref bufferIndex);

        SendFtdiCmd(buffer, bufferIndex);

        // Read the answer
        var readBuf = new byte[data.Length];
        var totalRead = 0u;

        while (totalRead < data.Length)
        {
            uint currentRead = 0;
            Device?.Read(readBuf, (uint)(data.Length - totalRead), ref currentRead);
            totalRead += currentRead;
        }

        return readBuf;
    }

    private static void SendFtdiCmd(byte[] cmd, int size)
    {
        var written = 0u;
        Device?.Write(cmd, size, ref written);
    }

    /// Utility method. Sync MPSSE mode (invalid command «loopback test»)
    private static bool SyncMPSSE(FTDI device)
    {
        var written = 0u;
        var read = 0u;
        var badCmd = new byte[] { 0xAA }; // Unknown MPSSE command
        device.Write(badCmd, 1, ref written);

        var response = new byte[2];
        // FT232H should answer: 0xFA (command not recognized) + command 0xAA
        var timeout = DateTime.Now.AddSeconds(1);
        while (read < 2 && DateTime.Now < timeout)
        {
            var available = 0u;
            device.GetRxBytesAvailable(ref available);
            if (available >= 2)
                device.Read(response, 2, ref read);
        }

        return read == 2 && response[0] == 0xFA && response[1] == 0xAA;
    }
}

public static class Crc32
{
    private const uint Polynomial = 0xEDB88320u;
    private static readonly uint[] Table;

    static Crc32()
    {
        Table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var entry = i;
            for (var j = 0; j < 8; j++)
                entry = (entry & 1) == 1 ? (entry >> 1) ^ Polynomial : entry >> 1;
            Table[i] = entry;
        }
    }

    public static uint Compute(byte[] buffer, int length)
    {
        var crc = 0xFFFFFFFFu;
        for (var i = 0; i < length; i++)
        {
            var b = buffer[i];
            crc = (crc >> 8) ^ Table[(crc ^ b) & 0xFF];
        }

        return crc;
    }
}