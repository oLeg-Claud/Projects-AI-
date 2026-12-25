#ifndef BOARD_H
#define BOARD_H

#include <stdbool.h>
#include <stdint.h>

typedef enum { HAL_OK = 0, HAL_ERROR = 1 } HAL_StatusTypeDef;
typedef struct { int dummy; } SPI_HandleTypeDef;

extern SPI_HandleTypeDef hspi3;

HAL_StatusTypeDef HAL_SPI_TransmitReceive(
    SPI_HandleTypeDef *hspi, uint8_t *tx, uint8_t *rx, uint16_t size, uint32_t timeout);
void HAL_Delay(uint32_t ms);
uint32_t HAL_GetTick(void);

void board_delay_us(uint32_t us);
void board_cs(bool high);
void board_reset(bool high);
bool board_drdy(void);

#endif
