"""BENCH1 parts: pins (number, name) + symbol + footprint + library in one object (IR-1 source)."""
from etch_for_altium.design import Part

LIB = "Bench1"


class Res(Part):
    symbol, footprint, library, prefix = "RES", "RESC1608X55N", LIB, "R"
    pins = (("1", "1"), ("2", "2"))


class Cap(Part):
    symbol, footprint, library, prefix = "CAP", "CAPC1608X90N", LIB, "C"
    pins = (("1", "1"), ("2", "2"))


class Led(Part):
    symbol, footprint, library, prefix = "LED", "LEDC1608X80N", LIB, "LED"
    pins = (("1", "A"), ("2", "K"))


class Crystal4(Part):
    symbol, footprint, library, prefix = "CRYSTAL_4PAD", "XTAL3225-4", LIB, "Y"
    pins = (("1", "X1"), ("2", "CASE"), ("3", "X2"), ("4", "CASE"))


class UsbC2(Part):
    symbol, footprint, library, prefix = "USB_C_USB2", "USB_C_RECEPT_TOP_16P_USB2", LIB, "X"
    pins = (("1", "VBUS"), ("2", "CC1"), ("3", "CC2"), ("4", "GND"), ("5", "SHIELD"), ("6", "D+"), ("7", "D-"))


class SwdHeader(Part):
    symbol, footprint, library, prefix = "HDR_1X5_SWD", "HDR254P1X05V", LIB, "X"
    pins = (("1", "VTREF"), ("2", "SWDIO"), ("3", "SWCLK"), ("4", "NRST"), ("5", "GND"))


class I2cHeader(Part):
    symbol, footprint, library, prefix = "HDR_1X4_I2C", "HDR254P1X04V", LIB, "X"
    pins = (("1", "3V3"), ("2", "SDA"), ("3", "SCL"), ("4", "GND"))


class Ap2112k33(Part):
    symbol, footprint, library, prefix = "LDO_3V3_SOT23-5", "SOT95P280X145-5N", LIB, "U"
    pins = (("1", "VIN"), ("2", "GND"), ("3", "EN"), ("4", "NC"), ("5", "VOUT"))


class Lm75(Part):
    symbol, footprint, library, prefix = "TEMP_SENSOR_I2C", "SOIC127P600X175-8N", LIB, "U"
    pins = (("1", "SDA"), ("2", "SCL"), ("3", "OS"), ("4", "GND"), ("5", "A2"), ("6", "A1"), ("7", "A0"),
            ("8", "VDD"))


class Usblc6(Part):
    symbol, footprint, library, prefix = "USBLC6-2SC6", "SOT95P280X145-6N", LIB, "U"
    pins = (("1", "IO1"), ("2", "GND"), ("3", "IO2"), ("4", "IO2"), ("5", "VBUS"), ("6", "IO1"))


class Button(Part):
    symbol, footprint, library, prefix = "BUTTON", "SW_TS1187A", LIB, "S"
    pins = (("1", "1"), ("2", "2"))


class Stm32f103cbu6(Part):
    symbol, footprint, library, prefix = "STM32F103CBU6", "QFN50P700X700X60-49N", LIB, "U"
    pins = (
        ("1", "VBAT"), ("2", "PC13"), ("3", "PC14"), ("4", "PC15"), ("5", "PD0-OSC_IN"), ("6", "PD1-OSC_OUT"),
        ("7", "NRST"), ("8", "VSSA"), ("9", "VDDA"), ("10", "PA0"), ("11", "PA1"), ("12", "PA2"), ("13", "PA3"),
        ("14", "PA4"), ("15", "PA5"), ("16", "PA6"), ("17", "PA7"), ("18", "PB0"), ("19", "PB1"), ("20", "PB2"),
        ("21", "PB10"), ("22", "PB11"), ("23", "VSS"), ("24", "VDD"), ("25", "PB12"), ("26", "PB13"),
        ("27", "PB14"), ("28", "PB15"), ("29", "PA8"), ("30", "PA9"), ("31", "PA10"), ("32", "PA11"),
        ("33", "PA12"), ("34", "PA13"), ("35", "VSS"), ("36", "VDD"), ("37", "PA14"), ("38", "PA15"),
        ("39", "PB3"), ("40", "PB4"), ("41", "PB5"), ("42", "PB6"), ("43", "PB7"), ("44", "BOOT0"), ("45", "PB8"),
        ("46", "PB9"), ("47", "VSS"), ("48", "VDD"), ("49", "VSS_EP"),
    )
