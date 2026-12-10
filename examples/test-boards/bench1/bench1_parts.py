"""BENCH1 parts: pins (number, name) + symbol + footprint + library in one object (IR-1 source; IR-2: Symbol/Footprint objects from bench1_library)."""
from etch_for_altium.design import Part

import bench1_library as L


class Res(Part):
    symbol, footprint, prefix = L.SYM_RES, L.FP_RESC1608X55N, "R"
    pins = (("1", "1"), ("2", "2"))


class Cap(Part):
    symbol, footprint, prefix = L.SYM_CAP, L.FP_CAPC1608X90N, "C"
    pins = (("1", "1"), ("2", "2"))


class Led(Part):
    symbol, footprint, prefix = L.SYM_LED, L.FP_LEDC1608X80N, "LED"
    pins = (("1", "A"), ("2", "K"))


class Crystal4(Part):
    symbol, footprint, prefix = L.SYM_CRYSTAL_4PAD, L.FP_XTAL3225_4, "Y"
    pins = (("1", "X1"), ("2", "CASE"), ("3", "X2"), ("4", "CASE"))


class UsbC2(Part):
    symbol, footprint, prefix = L.SYM_USB_C_USB2, L.FP_USB_C_RECEPT_TOP_16P_USB2, "X"
    pins = (("1", "VBUS"), ("2", "CC1"), ("3", "CC2"), ("4", "GND"), ("5", "SHIELD"), ("6", "D+"), ("7", "D-"))


class SwdHeader(Part):
    symbol, footprint, prefix = L.SYM_HDR_1X5_SWD, L.FP_HDR254P1X05V, "X"
    pins = (("1", "VTREF"), ("2", "SWDIO"), ("3", "SWCLK"), ("4", "NRST"), ("5", "GND"))


class I2cHeader(Part):
    symbol, footprint, prefix = L.SYM_HDR_1X4_I2C, L.FP_HDR254P1X04V, "X"
    pins = (("1", "3V3"), ("2", "SDA"), ("3", "SCL"), ("4", "GND"))


class Ap2112k33(Part):
    symbol, footprint, prefix = L.SYM_LDO_3V3_SOT23_5, L.FP_SOT95P280X145_5N, "U"
    pins = (("1", "VIN"), ("2", "GND"), ("3", "EN"), ("4", "NC"), ("5", "VOUT"))


class Lm75(Part):
    symbol, footprint, prefix = L.SYM_TEMP_SENSOR_I2C, L.FP_SOIC127P600X175_8N, "U"
    pins = (("1", "SDA"), ("2", "SCL"), ("3", "OS"), ("4", "GND"), ("5", "A2"), ("6", "A1"), ("7", "A0"),
            ("8", "VDD"))


class Usblc6(Part):
    symbol, footprint, prefix = L.SYM_USBLC6_2SC6, L.FP_SOT95P280X145_6N, "U"
    pins = (("1", "IO1"), ("2", "GND"), ("3", "IO2"), ("4", "IO2"), ("5", "VBUS"), ("6", "IO1"))


class Button(Part):
    symbol, footprint, prefix = L.SYM_BUTTON, L.FP_SW_TS1187A, "S"
    pins = (("1", "1"), ("2", "2"))


class Stm32f103cbu6(Part):
    symbol, footprint, prefix = L.SYM_STM32F103CBU6, L.FP_QFN50P700X700X60_49N, "U"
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
