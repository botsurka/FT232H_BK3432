# FT232H to BK3432 Programmer

## Usage
### CLI
Write firmware:

FT232H_BK3432.exe -write <firmware_file.bin> -mac <11:22:33:44:55:66>

### Interactive
Run FT232H_BK3432.exe without arguments

## FT232H to BK3432 Pin assignment
* AD0 -> P06 - CLK
* AD1 -> P04 - MOSI
* AD2 -> P05 - MISO
* AD3 -> P07 - CS (SS, NSS)
* AD4 -> RSTN - RESET