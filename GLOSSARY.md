# DSPi Console (Windows)

Domain language for the Windows control application (`DSPi-Console-Windows`) and its USB / network protocol boundary with DSPi hardware.

## Device & Protocol States

**Unprobed**:
A newly opened connection whose protocol capability has not yet been verified via `SYS.PROTOCOL_INFO`.
_Avoid_: Unknown, uninitialized

**Legacy device**:
A board running firmware `1.1.6` or older, using the pre-paged 8-bit vendor opcodes (`0x7F` platform read and `0xF0` bootloader entry only).
_Avoid_: Old board, 1.1.6 device

**Paged device**:
A board running firmware `1.1.7` or newer, addressed by 16-bit `(page, command)` identifiers over interface 2.
_Avoid_: Modern device, new protocol

**Safety gate**:
The per-connection state guard on the transport that blocks any opcode not permitted in the connection's current **Unprobed**, **Legacy device**, or **Paged device** state.
_Avoid_: Command filter, protocol guard

## Commands & Errors

**Refused write**:
A `SET` request that reached a **Paged device** and was rejected by firmware with a `VC_ERR_*` status reported through `SYS.LAST_RESULT`.
_Avoid_: USB error, failed write

**Transport error**:
A USB or network link failure (such as a timeout or dropped connection) where no firmware `VC_ERR_*` status was returned.
_Avoid_: Refused write, device error

## Pins & Audio

**Stored pin**:
A GPIO number saved in a function's configuration while that function is switched off, so the pin is remembered without being claimed.
_Avoid_: Parked pin, inactive pin

**Held pin**:
A GPIO number actively claimed by an enabled function on the board, unavailable to other functions until released.
_Avoid_: Active pin, used pin, locked pin
