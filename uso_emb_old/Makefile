# ============================================================================
# USO32-2 (Silicon Labs SiM3U166 + TI ADS1282IPW + CP2102) Firmware Makefile
#
# Targets:
#   make              - Build bootloader, application, and dist/uso32_old_factory.{bin,hex}
#   make test         - Compile & run host C unit tests (uses native gcc, no ARM toolchain needed)
#   make check-syntax - Host syntax-check ALL ARM C sources against vendored Si32 headers
#   make flash-factory- Flash combined factory image via ST-Link v2 + OpenOCD
#   make clean        - Remove build/ and dist/
#
# Per-unit device number override:
#   make DEVICE_NUMBER=7
# ============================================================================

PREFIX        ?= arm-none-eabi-
CC             = $(PREFIX)gcc
OBJCOPY        = $(PREFIX)objcopy
SIZE           = $(PREFIX)size
HOST_CC       ?= gcc
PYTHON        ?= python3
OPENOCD       ?= openocd

DEVICE_NUMBER ?= 1

BUILD_DIR      = build
DIST_DIR       = dist

INCLUDES       = -Iinclude \
                 -Ivendor/si32/si32Hal/sim3u1xx \
                 -Ivendor/si32/si32Hal/SI32_Modules

CPU_FLAGS      = -mcpu=cortex-m3 -mthumb -mfloat-abi=soft
COMMON_CFLAGS  = $(CPU_FLAGS) $(INCLUDES) \
                 -std=c11 -Os -Wall -Wextra -Werror \
                 -MMD -MP \
                 -ffunction-sections -fdata-sections -fno-common \
                 -DUSO_DEVICE_NUMBER=$(DEVICE_NUMBER)u

BOOT_CFLAGS    = $(COMMON_CFLAGS) -DUSO_BOOTLOADER
APP_CFLAGS     = $(COMMON_CFLAGS)

BOOT_LDFLAGS   = $(CPU_FLAGS) -Tlinker/boot.ld -nostdlib -nostartfiles -Wl,--gc-sections -lgcc
APP_LDFLAGS    = $(CPU_FLAGS) -Tlinker/app.ld --specs=nano.specs --specs=nosys.specs -Wl,--gc-sections -lm -lc -lgcc

BOOT_SRCS      = src/startup_sim3u166.c \
                 src/board.c \
                 src/uart_link.c \
                 src/boot_flash.c \
                 src/boot_core.c \
                 src/boot_wire.c \
                 src/boot_main.c

APP_SRCS       = src/startup_sim3u166.c \
                 src/board.c \
                 src/uart_link.c \
                 src/ads1282.c \
                 src/ads1282_decode.c \
                 src/dsp.c \
                 src/protocol.c \
                 src/uso_proto_v2.c \
                 src/main.c

BOOT_OBJS      = $(patsubst src/%.c,$(BUILD_DIR)/boot/%.o,$(BOOT_SRCS))
APP_OBJS       = $(patsubst src/%.c,$(BUILD_DIR)/app/%.o,$(APP_SRCS))
BOOT_DEPS      = $(BOOT_OBJS:.o=.d)
APP_DEPS       = $(APP_OBJS:.o=.d)
DEVICE_FLAG    = $(BUILD_DIR)/device_number.flag

.PHONY: all filters boot app factory test check-syntax flash-factory clean FORCE

all: factory

filters: src/filter_coeffs.inc

src/filter_coeffs.inc: scripts/generate_filters.py
	$(PYTHON) scripts/generate_filters.py

$(DEVICE_FLAG): FORCE | $(BUILD_DIR)
	@echo "$(DEVICE_NUMBER)" > $@.tmp
	@cmp -s $@.tmp $@ 2>/dev/null || mv $@.tmp $@
	@rm -f $@.tmp

$(BUILD_DIR)/boot/%.o: src/%.c $(DEVICE_FLAG) | $(BUILD_DIR)/boot
	$(CC) $(BOOT_CFLAGS) -c $< -o $@

$(BUILD_DIR)/app/%.o: src/%.c src/filter_coeffs.inc $(DEVICE_FLAG) | $(BUILD_DIR)/app
	$(CC) $(APP_CFLAGS) -c $< -o $@

-include $(BOOT_DEPS) $(APP_DEPS)

$(BUILD_DIR)/boot $(BUILD_DIR)/app $(DIST_DIR):
	mkdir -p $@

$(BUILD_DIR)/uso32_old_boot.elf: $(BOOT_OBJS) linker/boot.ld
	$(CC) $(BOOT_OBJS) $(BOOT_LDFLAGS) -Wl,-Map=$(BUILD_DIR)/uso32_old_boot.map -o $@
	$(SIZE) $@

$(BUILD_DIR)/uso32_old_boot.bin: $(BUILD_DIR)/uso32_old_boot.elf
	$(OBJCOPY) -O binary $< $@

$(BUILD_DIR)/uso32_old_boot.hex: $(BUILD_DIR)/uso32_old_boot.elf
	$(OBJCOPY) -O ihex $< $@

$(BUILD_DIR)/uso32_old_app.elf: $(APP_OBJS) linker/app.ld
	$(CC) $(APP_OBJS) $(APP_LDFLAGS) -Wl,-Map=$(BUILD_DIR)/uso32_old_app.map -o $@
	$(SIZE) $@

$(BUILD_DIR)/uso32_old_app.bin: $(BUILD_DIR)/uso32_old_app.elf
	$(OBJCOPY) -O binary $< $@

$(BUILD_DIR)/uso32_old_app.hex: $(BUILD_DIR)/uso32_old_app.elf
	$(OBJCOPY) -O ihex $< $@

boot: $(BUILD_DIR)/uso32_old_boot.bin $(BUILD_DIR)/uso32_old_boot.hex

app: $(BUILD_DIR)/uso32_old_app.bin $(BUILD_DIR)/uso32_old_app.hex

factory: boot app | $(DIST_DIR)
	$(PYTHON) scripts/export_firmware.py --build-dir $(BUILD_DIR) --dist-dir $(DIST_DIR)

flash-factory: factory
	$(OPENOCD) -f openocd/sim3u166_stlink.cfg \
		-c "program $(DIST_DIR)/uso32_old_factory.bin 0x00000000 verify reset exit"

# Host unit tests (portable C core: legacy + V2 + ADS1282 decode + 250 Hz DSP + UBL1 bootloader)
HOST_TEST_SRCS = tests/test_uso_old.c \
                 src/protocol.c \
                 src/uso_proto_v2.c \
                 src/dsp.c \
                 src/ads1282_decode.c \
                 src/boot_core.c \
                 src/boot_wire.c

test: src/filter_coeffs.inc | $(BUILD_DIR)
	$(HOST_CC) -std=c11 -O2 -Wall -Wextra -Werror $(INCLUDES) -DUSO_DEVICE_NUMBER=7u \
		$(HOST_TEST_SRCS) -lm -o $(BUILD_DIR)/test_uso_old
	./$(BUILD_DIR)/test_uso_old
	$(PYTHON) -m py_compile scripts/generate_filters.py scripts/export_firmware.py tools/uso_bootloader.py

# Syntax-check ALL ARM-specific sources against vendored Silicon Labs Si32 register headers on host
check-syntax: src/filter_coeffs.inc
	@for f in $(sort $(BOOT_SRCS) $(APP_SRCS)); do \
		echo "Syntax-checking $$f ..."; \
		$(HOST_CC) -std=c11 -fsyntax-only -Wall -Wextra -Werror $(INCLUDES) \
			-Wno-unused-function -DUSO_DEVICE_NUMBER=1u "$$f" || exit 1; \
	done
	@echo "All C sources passed host -Wall -Wextra -Werror syntax check!"

$(BUILD_DIR):
	mkdir -p $@

clean:
	rm -rf $(BUILD_DIR) $(DIST_DIR)
