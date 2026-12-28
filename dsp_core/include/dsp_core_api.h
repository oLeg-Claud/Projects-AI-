#ifndef DSP_CORE_API_H
#define DSP_CORE_API_H

#include <stdint.h>
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32) || defined(__CYGWIN__)
  #ifdef DSPCORE_EXPORTS
    #define DSPCORE_API __declspec(dllexport)
  #elif defined(DSPCORE_STATIC)
    #define DSPCORE_API
  #else
    #define DSPCORE_API __declspec(dllimport)
  #endif
  #define DSPCORE_CALL __stdcall
#else
  #if __GNUC__ >= 4
    #define DSPCORE_API __attribute__((visibility("default")))
  #else
    #define DSPCORE_API
  #endif
  #define DSPCORE_CALL
#endif

/* ============================================================================
 * Constants matching legacy PROWODKA & TZ §3.2
 * ============================================================================ */
#define DSP_DLPOL_R        13
#define DSP_SYNC_CHIPS     128
#define DSP_VEC_CHIPS      32
#define DSP_SYNC_SAMPLES   (DSP_SYNC_CHIPS * DSP_DLPOL_R)  /* 1664 */
#define DSP_VEC_SAMPLES    (DSP_VEC_CHIPS  * DSP_DLPOL_R)  /* 416  */
#define DSP_MAX_VECTORS    128
#define DSP_RM14_CODES     16

/* ============================================================================
 * Enumerations (C ABI safe int32_t)
 * ============================================================================ */
typedef enum DspSourceType {
    DSP_SRC_LEGACY_SERIAL = 0,  /* Legacy USO: 57600 8N1, 5-byte (24-bit) / 6-byte (32-bit uco32) */
    DSP_SRC_NEW_ADC32     = 1,  /* New 32-bit ADC USO: 8 samples/half-period (256 samples/vector) */
    DSP_SRC_FILE_PLAYER   = 2   /* Reserved retired value: .smp is not a supported source */
} DspSourceType;

typedef enum DspFrameFormat {
    DSP_FMT_STD_GK        = 1,  /* №1: ZTS + GK, no pauses (39 vectors) */
    DSP_FMT_NDM_GK_RETR   = 2,  /* №2: GK + NDM + Repeater (104 vectors + 7 pauses) */
    DSP_FMT_GK_RETR       = 11, /* №11: GK + Repeater (43 vectors + 4 pauses) */
    DSP_FMT_STD           = 12, /* №12: Short without GK (33 vectors) */
    DSP_FMT_STD_RETR      = 13, /* №13: Without GK + Repeater (37 vectors + 4 pauses) */
    DSP_FMT_GEOMASH_256   = 28, /* ZBT-AMK: four 64-bit subframes, 59 slots */
    DSP_FMT_GEOMASH_256_RETR = 29, /* 63 slots including four single-slot pauses */
    DSP_FMT_GEOMASH       = 30, /* ZBT-AMK: two 64-bit subframes, 33 slots */
    DSP_FMT_GEOMASH_RETR  = 31  /* 35 slots including two single-slot pauses */
} DspFrameFormat;

typedef enum DspToolfaceChannel {
    DSP_TF_GRAV = 0, /* Gravity toolface (OTK1..7) */
    DSP_TF_MAG  = 1, /* Magnetic / Azimuthal toolface (AZ_OTK1..7) */
    DSP_TF_STAT = 2  /* High-resolution static toolface (OTKu) */
} DspToolfaceChannel;

typedef enum DspStatusCode {
    DSP_OK                  = 0,
    DSP_ERR_INVALID_ARG     = -1,
    DSP_ERR_PORT_OPEN       = -2,
    DSP_ERR_FILE_OPEN       = -3,
    DSP_ERR_ALREADY_RUNNING = -4,
    DSP_ERR_NOT_FOUND       = -5,
    DSP_ERR_OVERFLOW        = -6
} DspStatusCode;

/* ============================================================================
 * Configuration & POD Output Structures (P/Invoke compatible)
 * ============================================================================ */
typedef struct DspConfig {
    int32_t source_type;       /* DspSourceType */
    char    port_or_path[260]; /* Serial port ("COM3", "/dev/ttyUSB0") */
    int32_t uso_bit_mode;      /* 24 or 32 (uco32) */
    int32_t gain_index;        /* Manual 0..5 -> 0x20..0x25 (24-bit) / 0x90..0x95 (32-bit) */
    double  carrier_freq_hz;   /* 16, 10, 7, 5, 3.6, 2.5, 1.8 */
    double  sample_rate_hz;    /* 250.0 for legacy USO; or 16.0 * carrier_freq_hz for new 8 sps/bit USO */
    int32_t corrector_enabled; /* 1 -> 0x71, 0 -> 0x72 */
    int32_t format_id;         /* DspFrameFormat (1, 2, 11, 12, 13, 28, 29, 30, 31) */
    int32_t ncod;              /* RM(1,4) codebook: 0 or 1 */
    int32_t search_window_ig;  /* Sliding window ±iG samples (default 13) */
    int32_t dcp_threshold;     /* Reliability threshold % (0..100, default 55) */
    int32_t enable_step_track; /* 1 = enable PIK5/ID dynamic H drift tracking */
    int32_t playback_speed;    /* Reserved for ABI compatibility; ignored */
    char    fir_file_path[260];/* Optional path to KIH*.dat file (empty = passthrough / built-in) */

    /* Reference geophysical parameters for surface inclinometry */
    double  ref_hop_nt;        /* Reference magnetic field Hop, nT (e.g. 46500) */
    double  ref_dip_deg;       /* Reference magnetic dip, deg (e.g. 71.0) */
    double  ref_dec_deg;       /* Magnetic declination + convergence ums, deg */
    double  ref_az_op_deg;     /* Reference azimuth for NUBT Hz sign resolution */
    double  kgk_zts;           /* Gamma-ray scale factor (default 1.0) */
    int32_t use_nubt;          /* 1 = enable NUBT short-collar correction */
} DspConfig;

typedef struct DspToolfaceEvent {
    int64_t  timestamp_us;     /* Monotonic/epoch microseconds */
    int32_t  channel;          /* DspToolfaceChannel */
    int32_t  vector_index;     /* Index within frame where OTK completed */
    double   angle_deg;        /* 0.0 .. 360.0 */
    int32_t  reliability_pct;  /* 0 .. 100 */
    double   latency_ms;       /* Measured DSP decode latency */
} DspToolfaceEvent;

typedef struct DspVectorEvent {
    int32_t  frame_number;
    int32_t  vector_index;
    int32_t  total_vectors;
    uint8_t  code_5bit;        /* 0..31 */
    int32_t  reliability_pct;  /* 0..100 */
    int32_t  peak_offset_ig;   /* Best offset inside [-iG, +iG] */
    int32_t  phase_polarity;   /* +1 or -1 */
    int32_t  code_scores_pct[DSP_RM14_CODES]; /* Signed normalized correlation % (-100..+100) for all 16 RM(1,4) codes */
} DspVectorEvent;

typedef struct DspFrameData {
    int32_t  frame_number;
    int32_t  format_id;
    int32_t  is_static_mode;   /* ctat (1 = static, 0 = drilling) */
    int32_t  service_mode;     /* iot (0..10) */
    int32_t  phase_polarity;   /* +1 or -1 */
    int32_t  sync_corr_pct;    /* Sync preamble correlation % */
    double   step_h;           /* Current resampler step H */
    int32_t  last_pik_drift;   /* Last PIK5 drift correction ID */
    int32_t  qual_stat;        /* Static quality flag */
    int32_t  crc_valid;        /* Reserved legacy field; -1 = N/A. Geomash payload has no specified CRC32. */

    /* ZTS Inclinometry & Toolface */
    double   otk_grav_deg;
    double   otk_mag_deg;
    double   otk_stat_deg;
    double   zu_deg;
    double   az_raw_deg;
    double   az_korr_deg;      /* -9999.0 if invalid */
    double   az_true_deg;      /* -9999.0 if invalid */
    double   gk_zts;
    double   g_total;
    double   gx, gy, gz;
    int32_t  hx, hy, hz;       /* nT */
    double   h_total;          /* nT */
    double   dip_calc_deg;

    /* ZTS Service */
    int32_t  rpm_zts;
    double   temp_zts;
    double   volt_zts;
    int32_t  vibr_zts;
    int32_t  battery_pct;
    double   kks_signal_mv;

    /* NDM (Near-Bit Module, Format 2) */
    double   zu_ndm_deg;
    double   gk_up_ndm;
    double   gk_dn_ndm;
    double   temp_ndm;
    int32_t  rpm_ndm;
    double   wob_ndm;
    double   torque_ndm;
    double   press_ndm;
    int32_t  tok_ndm;
    double   peak_ndm;
    double   du_ndm;
    double   mah_ndm;

    /* Raw decoded vectors & reliabilities */
    int32_t  vector_count;
    uint8_t  vectors_5bit[DSP_MAX_VECTORS];
    uint8_t  reliabilities[DSP_MAX_VECTORS];
} DspFrameData;

/* Additive API: existing DspFrameData/PInvoke layout is unchanged.
 * Payload is opaque Korvet data, not measurements. Each 13-vector block carries
 * 64 data bits followed by a separate quality bit (1 = acquisition error).
 * service_raw is this frame's 10-bit service value: mode 2 = 0.1 V,
 * mode 4 = 0.1 A, mode 8 = 0.1 mV (KKS), mode 9 = battery percent.
 * Reliabilities are minima of the contributing vectors, not CRC validity. */
typedef struct DspGeomashData {
    int32_t subframe_count;
    int32_t counter;           /* low five bits of bridge Count */
    int32_t is_repeater;
    int32_t service_raw;
    int32_t service_reliability;
    uint8_t payload[4][8];
    uint8_t quality[4];
    uint8_t reliability[4];
} DspGeomashData;

/* Decode a complete ZBT-AMK frame snapshot; no hardware access, no CRC gate.
 * Returns INVALID_ARG for other formats, NOT_FOUND for an incomplete snapshot. */
DSPCORE_API int32_t DSPCORE_CALL dsp_decode_geomash_frame_v1(
    const DspFrameData* frame, DspGeomashData* output);

typedef struct DspSignalBlock {
    const double* raw_samples;
    const double* filtered_samples;
    int32_t       sample_count;
    int32_t       overflow_flag; /* bit0: invalid/overflow block; bit1: discontinuity before block */
} DspSignalBlock;

/* ============================================================================
 * Callback Types (Zero-Latency Architecture — TZ §3.4)
 * ============================================================================ */
typedef void (DSPCORE_CALL *DspOnToolfaceCallback)(const DspToolfaceEvent* evt, void* user_data);
typedef void (DSPCORE_CALL *DspOnVectorCallback)(const DspVectorEvent* evt, void* user_data);
typedef void (DSPCORE_CALL *DspOnFrameCallback)(const DspFrameData* frame, void* user_data);
typedef void (DSPCORE_CALL *DspOnSignalCallback)(const DspSignalBlock* block, void* user_data);

typedef struct DspCallbacks {
    DspOnToolfaceCallback on_toolface;
    DspOnVectorCallback   on_vector;
    DspOnFrameCallback    on_frame;
    DspOnSignalCallback   on_signal;
    void*                 user_data;
} DspCallbacks;

/* Optional, versioned extension. Available only inside on_signal on the same thread.
 * Sample positions are fractional offsets in the current pipeline segment. */
typedef struct DspHistoryGrid {
    double sp, step, phase, period;
    uint8_t codes[DSP_MAX_VECTORS], quality[DSP_MAX_VECTORS];
    int32_t prior_count, frame_number; /* prior_count > 0: confirmed replay request */
    double vector_start[DSP_MAX_VECTORS];
    int32_t sync_pct, drift;
} DspHistoryGrid;
typedef struct DspHistoryBlock {
    DspConfig config;
    int64_t segment, first_sample;
    double filter_delay;
    int32_t count;
    const DspHistoryGrid* grids;
    uint32_t has_clock, batch_index, batch_ms, batch_offset;
} DspHistoryBlock;
typedef struct DspHistoryResult {
    DspFrameData frame;
    double positions[DSP_MAX_VECTORS];
    double values[DSP_MAX_VECTORS];
    int32_t kinds[DSP_MAX_VECTORS]; /* OTK 1..3, GK 4, NDM up/down 5/6 */
    double resolved_sp;
} DspHistoryResult;
DSPCORE_API const DspHistoryBlock* DSPCORE_CALL dsp_history_block_v1(void);
/* Zero profile before starting a chain. Success updates profile, previous SP and local interval. */
DSPCORE_API int32_t DSPCORE_CALL dsp_history_previous_v1(
    const DspConfig* cfg, DspHistoryGrid* next, int32_t intervals, double profile[13],
    int64_t first, const double* samples, int32_t count);
DSPCORE_API int32_t DSPCORE_CALL dsp_history_decode_v1(
    const DspConfig* cfg, const DspHistoryGrid* grid, int64_t first_sample,
    const double* filtered, int32_t count, DspHistoryResult* result);

/* Opaque engine handle */
typedef struct DspEngine DspEngine;

/* ============================================================================
 * Public C ABI Functions
 * ============================================================================ */

/** Populate a DspConfig structure with safe default values. */
DSPCORE_API void DSPCORE_CALL dsp_config_default(DspConfig* cfg);

/** Create a DSP engine. Returns NULL on allocation failure or an unsupported source_type. */
DSPCORE_API DspEngine* DSPCORE_CALL dsp_create(const DspConfig* cfg, const DspCallbacks* callbacks);

/** Destroy a DSP engine instance (stops worker thread if active). */
DSPCORE_API void DSPCORE_CALL dsp_destroy(DspEngine* engine);

/** Update runtime parameters. An unsupported source_type returns DSP_ERR_INVALID_ARG without applying changes. */
DSPCORE_API int32_t DSPCORE_CALL dsp_configure(DspEngine* engine, const DspConfig* cfg);

/** Load FIR filter coefficients from a legacy KIH*.dat text file. Returns tap count or < 0 on error. */
DSPCORE_API int32_t DSPCORE_CALL dsp_load_fir_file(DspEngine* engine, const char* path);

/** Start background acquisition thread for configured IUsoSource. */
DSPCORE_API int32_t DSPCORE_CALL dsp_start(DspEngine* engine);

/** Stop background acquisition thread cleanly. */
DSPCORE_API void DSPCORE_CALL dsp_stop(DspEngine* engine);

/**
 * Push raw ADC samples directly into the DSP pipeline (synchronous mode for
 * unit tests, custom drivers, or offline batch processing without background threads).
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_push_samples(
    DspEngine* engine,
    const double* samples,
    int32_t count,
    int32_t overflow_flag
);

/** Copy latest decoded frame state safely. */
DSPCORE_API int32_t DSPCORE_CALL dsp_get_last_frame(DspEngine* engine, DspFrameData* out_frame);

/** Query current resampler step H and active SIMD acceleration string ("AVX2", "SSE2", "SCALAR"). */
DSPCORE_API double DSPCORE_CALL dsp_get_step_h(const DspEngine* engine);
DSPCORE_API const char* DSPCORE_CALL dsp_get_simd_isa(void);

/** Returns 1 if background acquisition worker is currently active, 0 otherwise. */
DSPCORE_API int32_t DSPCORE_CALL dsp_is_running(const DspEngine* engine);

/**
 * Probe a serial port using the legacy USO32 handshake (TRAEKT2k.cpp N_USO):
 *   TX 0x10 (stop stream) -> purge -> TX 0xAA -> TX 0x66 -> RX [0x01, <USO_ID>, _, _, 0xFF]
 * Returns DSP_OK and writes *out_uso_id if detected, or negative DspStatusCode.
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_probe_legacy_uso(const char* port_name, int32_t* out_uso_id);

/**
 * Automatically enumerate all OS serial ports (Windows SERIALCOMM registry / Linux ttyUSB+ttyACM)
 * and probe each port until a legacy USO32 responds to 0x66.
 * Writes the discovered port name (e.g. "COM4" or "/dev/ttyUSB0") into out_port_buf and sets *out_uso_id.
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_scan_legacy_uso(
    char* out_port_buf,
    int32_t buf_len,
    int32_t* out_uso_id
);

/**
 * Same as dsp_scan_legacy_uso, plus writes human-readable per-port probe diagnostics
 * (found COM ports, open errors, raw hex replies) into out_diag_buf.
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_scan_legacy_uso_diag(
    char* out_port_buf,
    int32_t buf_len,
    int32_t* out_uso_id,
    char* out_diag_buf,
    int32_t diag_len
);

/**
 * Utility: Parse one legacy 5-byte (24-bit) or 6-byte (32-bit uco32) USO packet.
 * Verifies 0x00 header and 0xFF/0xFE trailer. Returns DSP_OK, DSP_ERR_OVERFLOW (0xFE), or DSP_ERR_INVALID_ARG.
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_parse_legacy_packet(
    const uint8_t* packet,
    int32_t packet_len,
    int32_t bit_mode,
    int32_t* out_sample
);

/* ============================================================================
 * USO-32 Dual-Mode Protocol V2 Extensions (Strictly Additive C ABI)
 * ============================================================================ */

/**
 * Hardware & on-MCU DSP options for USO-32 Protocol V2 (sizeof = 56 bytes, align = 8).
 * Ignored gracefully when connected to a legacy USO32 device.
 */
typedef struct DspUsoV2Options {
    int32_t adaptive_rate;      /* 1 = auto select ADS1262 DR+decim from carrier_freq_hz, 0 = manual */
    int32_t dr_code;            /* 0x04(20), 0x05(50), 0x06(60), 0x07(100), 0x08(400), 0x09(1200), 0x0A(2400) */
    int32_t decimation;         /* 0 = auto, or 1..16 */
    int32_t adc_filter;         /* 0=Sinc1, 1=Sinc2, 2=Sinc3, 3=Sinc4, 4=FIR(<=20 SPS) */
    int32_t chop_enabled;       /* 0 = off, 1 = ADS1262 CHOP enabled */
    int32_t vbias_enabled;      /* 1 = enable ADS1262 VBIAS level-shift */
    int32_t inpmux;             /* 0x89=AIN8/9, 0xFF=short, 0xBB=temp, 0xCC=AVDD, 0xDD=DVDD */
    int32_t mcu_lpf_mode;       /* 0=Bypass (default, PC linear-phase FIR), 1=Dynamic Butter4, 2=Legacy Butter10 */
    double  mcu_lpf_cutoff_hz;  /* 0.0 = auto */
    double  mcu_hpf_cutoff_hz;  /* 0.0 = off on MCU (default, PC 0.1 Hz HPF), >0 = legacy MCU HPF */
    int32_t batch_size;         /* 0 = auto (~25 ms cadence), or 1..10 samples/frame */
    int32_t auto_recover;       /* 1 = V2 auto-recover transient ADC/USB glitches */
} DspUsoV2Options;

/**
 * Active hardware/protocol runtime telemetry & diagnostics (sizeof = 96 bytes, align = 8).
 */
typedef struct DspUsoRuntimeInfo {
    int32_t  protocol_version;      /* 0 = disconnected, 1 = Legacy uco32, 2 = USO-NG V2 */
    int32_t  uso_id;                /* Device number (1..255) */
    int32_t  fw_major;
    int32_t  fw_minor;
    int32_t  fw_patch;
    int32_t  adc_id;                /* ADS1262 ID register */
    int32_t  dr_code;
    int32_t  decimation;
    int32_t  adc_filter;
    int32_t  chop_enabled;
    int32_t  inpmux;
    int32_t  adc_status;            /* Latest ADS1262 STATUS byte */
    int32_t  hw_fault;              /* 1 if MCU reports ADC fault */
    int32_t  active_gain_index;     /* Active hardware PGA gain index (0..5 -> x1..x32) */
    double   active_sample_rate_hz; /* Exact active sample rate fed to VirtualGridResampler */
    double   hw_sample_rate_hz;     /* Raw ADS1262 hardware DR before decimation */
    uint32_t adc_clock_hz;          /* 7372800 (internal) or 4608000 (external Rev P X1) */
    uint32_t crc_errors;            /* Host + MCU V2 CRC-16 errors */
    uint32_t dropped_samples;       /* Detected sample gaps */
    uint32_t missed_drdy;
    uint32_t tx_overflows;
    uint32_t rx_packets;
} DspUsoRuntimeInfo;

/** Populate DspUsoV2Options with fixed-profile defaults (AUTO raw stream + PC filtering). */
DSPCORE_API void DSPCORE_CALL dsp_uso_v2_options_default(DspUsoV2Options* opts);

/** Apply V2 hardware/DSP options to an engine (takes effect immediately on next start or live if supported). */
DSPCORE_API int32_t DSPCORE_CALL dsp_set_uso_v2_options(DspEngine* engine, const DspUsoV2Options* opts);

/** Copy active USO protocol version, negotiated sample rate, and diagnostics. */
DSPCORE_API int32_t DSPCORE_CALL dsp_get_uso_info(DspEngine* engine, DspUsoRuntimeInfo* out_info);

/** Trigger on-device ADS1262 self-offset calibration (V2 only). */
DSPCORE_API int32_t DSPCORE_CALL dsp_uso_recalibrate(DspEngine* engine);

/** Trigger controlled ADS1262 hardware reset + re-init without power cycling (V2 only). */
DSPCORE_API int32_t DSPCORE_CALL dsp_uso_reset_adc(DspEngine* engine);

/** Query live MCU diagnostic counters over V2 CMD_GET_DIAG and update runtime info. */
DSPCORE_API int32_t DSPCORE_CALL dsp_uso_refresh_diag(DspEngine* engine);

/**
 * Control built-in PC-side front-end filter (DC-blocking HPF + linear-phase FIR carrier LPF):
 *   mode =  0 : Auto (enabled automatically for V2 streams when MCU LPF/HPF are bypassed; off for Legacy and manual sample injection)
 *   mode =  1 : Force ON (e.g. offline replay of raw 250/400/500 Hz recordings via dsp_push_samples)
 *   mode = -1 : Force OFF (bypass built-in PC filter)
 * Note: An explicitly loaded KIH*.dat file via dsp_load_fir_file() always overrides the built-in LPF.
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_set_pc_filter_mode(DspEngine* engine, int32_t mode);

/**
 * Copy recent continuous signed Sync Preamble (СП) correlation trace (-100..+100%)
 * evaluated in real time on the resampled virtual grid.
 * Returns number of trace points written into out_trace (0..max_count), or < 0 on error.
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_sync_window_points(DspEngine* engine);
DSPCORE_API int32_t DSPCORE_CALL dsp_get_locked_profile(DspEngine* engine, int32_t* out, int32_t capacity);

DSPCORE_API int32_t DSPCORE_CALL dsp_get_sync_corr_trace(
    DspEngine* engine,
    int32_t* out_trace,
    int32_t max_count,
    int32_t* out_live_pct,
    int32_t* out_locked_pct,
    int32_t* out_lock_count
);

/* ============================================================================
 * Accumulative Signed-Profile SP Search & Cautious Tracking (SP_SEARCH_SPEC §7, §12)
 * ============================================================================ */

typedef enum DspSpSearchState {
    DSP_SP_SEARCH    = 0, /* Parallel Fast SP + Accumulative signed-profile search */
    DSP_SP_CANDIDATE = 1, /* Candidate hypothesis extracted, awaiting forecast window */
    DSP_SP_VERIFYING = 2, /* Checking frozen forecast on NEW unseen SP observations */
    DSP_SP_TRACKING  = 3, /* Confirmed lock (Fast or Accum); cautious period tracking active */
    DSP_SP_RECOVERY  = 4  /* Confidence lost: period frozen, local forecast + global search */
} DspSpSearchState;

typedef enum DspSpBranch {
    DSP_SP_BRANCH_NONE  = 0,
    DSP_SP_BRANCH_FAST  = 1,
    DSP_SP_BRANCH_ACCUM = 2,
    DSP_SP_BRANCH_PAIR = 3,
    DSP_SP_BRANCH_FRAME_MAX = 4
} DspSpBranch;

typedef enum DspSpRejectReason {
    DSP_SP_REJECT_NONE          = 0,
    DSP_SP_REJECT_VERIFY_FAILED = 1,
    DSP_SP_REJECT_MANUAL_CANCEL = 2,
    DSP_SP_REJECT_OUTLIER       = 3,
    DSP_SP_REJECT_SIGNAL_LOST   = 4,
    DSP_SP_REJECT_GAP_RESET     = 5,
    DSP_SP_REJECT_BAD_CODES     = 6
} DspSpRejectReason;

/**
 * Diagnostics snapshot for SP search/tracking state machine (sizeof = 104 bytes, align = 8).
 */
typedef struct DspSpSearchStatus {
    int32_t state;                  /* DspSpSearchState */
    int32_t active_branch;          /* DspSpBranch */
    int32_t usable_frames;          /* Usable frames currently in accumulative history */
    int32_t span_frames;            /* Time span of history in nominal frame lengths */
    int32_t polarity;               /* +1, -1, or 0 if undecided */
    int32_t verify_hits;            /* Confirmed unseen SP observations during verification */
    int32_t verify_misses;          /* Missed/contradicted unseen SP observations */
    int32_t period_frozen;          /* 1 if cautious period updates are frozen */
    double  nominal_period_sec;     /* Exact nominal T0 (s) */
    double  estimated_period_sec;   /* Working / candidate period T (s) */
    double  drift_ppm;              /* Relative error 1e6 * (T - T0) / T0 */
    double  delta_t_max_sec;        /* Inherited DELTA bound |T - T0| < delta_t_max_sec (s) */
    double  profile_z_score;        /* Peak prominence vs guarded background RMS */
    double  profile_cosine;         /* Signed profile cosine match |cos(A_N, ref)| in [0..1] */
    double  competitor_ratio;       /* Best / second-best independent hypothesis ratio */
    double  accum_mean_peak;        /* Mean signed correlation peak |A_N(0)| in [0..1] */
    int32_t last_reject_reason;     /* DspSpRejectReason */
    int32_t channel_phase_deg_x10;  /* Estimated channel phase phi in 0.1 deg (-1800..+1800), 0 when undecided */
} DspSpSearchStatus;

/** Copy current SP search/tracking diagnostics snapshot. */
DSPCORE_API int32_t DSPCORE_CALL dsp_get_sp_search_status(
    DspEngine* engine,
    DspSpSearchStatus* out_status
);

/**
 * Copy latest accumulated signed SP profile A_N(u) over [-26..+26] virtual samples (53 doubles).
 * Returns number of points written (0 if none yet, or 53), or < 0 on error.
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_get_accum_profile(
    DspEngine* engine,
    double* out_profile,
    int32_t capacity
);

/**
 * Manual sync cancel (SP_SEARCH_SPEC §12): releases active lock, rejects current candidate,
 * and adds its (tau, T) to temporary exclusion so old history does not immediately re-lock.
 */
/* Select full-frame maximum (enabled=1) or automatic acquisition (0).
 * A bad RM code has separation from its runner-up below quality_pct (0..100).
 * bad_limit=-1 uses half the logical frame length; legacy defaults are 50, -1. */
DSPCORE_API int32_t DSPCORE_CALL dsp_set_frame_max_mode(
    DspEngine* engine, int32_t enabled, int32_t quality_pct, int32_t bad_limit);

DSPCORE_API int32_t DSPCORE_CALL dsp_cancel_sync(DspEngine* engine);

/**
 * Explicit full reset of SP accumulative history, exclusions, and search state (§12).
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_reset_sp_history(DspEngine* engine);

/* ============================================================================
 * Magnetic Azimuth Correction & Reliability Engine (AZIMUTH_CORRECTION_SPEC v1.1)
 * Strictly Additive C ABI — existing DspConfig / DspFrameData layouts unchanged.
 * ============================================================================ */

#define DSP_AZIMUTH_ABI_VERSION 1u

typedef enum DspAzimuthMethodMode {
    DSP_AZ_MODE_AUTO            = 0, /* Automatic Standard <-> NUBT with overlap, hysteresis & confirmation */
    DSP_AZ_MODE_MANUAL_STANDARD = 1, /* Diagnostic manual Standard (never bypasses validity checks) */
    DSP_AZ_MODE_MANUAL_NUBT     = 2  /* Diagnostic manual NUBT (never bypasses validity/branch checks) */
} DspAzimuthMethodMode;

typedef enum DspAzimuthMethod {
    DSP_AZ_METHOD_NONE     = 0,
    DSP_AZ_METHOD_STANDARD = 1,
    DSP_AZ_METHOD_NUBT     = 2
} DspAzimuthMethod;

typedef enum DspAzimuthStatus {
    DSP_AZ_STATUS_UNAVAILABLE = 0, /* No valid calculation, missing inputs, or awaiting switch confirmation */
    DSP_AZ_STATUS_AMBIGUOUS   = 1, /* Two distinct plausible NUBT branches without confident selection */
    DSP_AZ_STATUS_REDUCED     = 2, /* Unique solution with warnings or working uncertainty exceeded */
    DSP_AZ_STATUS_VALID       = 3  /* Method suitable, unique solution, checks and working uncertainty passed */
} DspAzimuthStatus;

typedef enum DspAzimuthRefFrame {
    DSP_AZ_FRAME_MAGNETIC = 0, /* Magnetic North */
    DSP_AZ_FRAME_TRUE     = 1, /* True (Geographic) North = Magnetic + Declination */
    DSP_AZ_FRAME_GRID     = 2  /* Grid North = True + grid_convergence_sign * MeridianConvergence */
} DspAzimuthRefFrame;

typedef enum DspAzimuthRefOrigin {
    DSP_AZ_REF_NONE           = 0,
    DSP_AZ_REF_OPERATOR       = 1, /* Operator-entered reference azimuth */
    DSP_AZ_REF_PREV_CONFIRMED = 2  /* Previous confirmed measurement / survey */
} DspAzimuthRefOrigin;

/* Bitmask reason codes (uint64_t) for hard failures, warnings, and diagnostics */
#define DSP_AZ_REASON_NONE                     (0ULL)
#define DSP_AZ_REASON_UNSUPPORTED_FORMAT       (1ULL << 0)  /* Format has no ZTS inclinometry (e.g. Geomash) */
#define DSP_AZ_REASON_INCOMPLETE_FRAME         (1ULL << 1)  /* Required ZU/OTKu/H/G fields missing or non-finite */
#define DSP_AZ_REASON_LOW_RECEPTION_REL        (1ULL << 2)  /* Vector reliability below threshold or CRC error */
#define DSP_AZ_REASON_SIGNAL_DISCONTINUITY     (1ULL << 3)  /* Overflow, transport gap, or PGA settling transient */
#define DSP_AZ_REASON_NON_STATIC_MODE          (1ULL << 4)  /* Frame captured in drilling mode (ctat=0) */
#define DSP_AZ_REASON_BAD_QUAL_STAT            (1ULL << 5)  /* Downhole static error bit QUAL_STAT=1 (ZBT-AMK) */
#define DSP_AZ_REASON_SENSOR_RANGE_SAT         (1ULL << 6)  /* H saturation / out of range or |G - G_ref| hard fail */
#define DSP_AZ_REASON_G_MODULUS_WARN           (1ULL << 7)  /* |G - G_ref| exceeds warning tolerance */
#define DSP_AZ_REASON_REF_PARAMS_UNCONFIRMED   (1ULL << 8)  /* Wellbore reference parameters are unconfirmed defaults */
#define DSP_AZ_REASON_REF_PARAMS_INVALID       (1ULL << 9)  /* Invalid Hop, Dip, Dec, Convergence, or G_ref */
#define DSP_AZ_REASON_MAG_AXIAL_ANOMALY_WARN   (1ULL << 10) /* |H_total - Hop| or |Dip - refDip| deviation (axial BHA interference) */
#define DSP_AZ_REASON_MAG_TRANSVERSE_EXCESS    (1ULL << 11) /* sqrt(Hx^2 + Hy^2) > Hop (uncompensable transverse anomaly) */
#define DSP_AZ_REASON_NEAR_VERTICAL            (1ULL << 12) /* Inclination near 0 or 180 deg (azimuth singular) */
#define DSP_AZ_REASON_STD_NEAR_90_DENOM        (1ULL << 13) /* |cos(ZU)| too small / Standard denominator singular */
#define DSP_AZ_REASON_STD_UNCERTAINTY_HIGH     (1ULL << 14) /* Standard propagated uncertainty exceeds limit */
#define DSP_AZ_REASON_NUBT_Q_NEGATIVE          (1ULL << 15) /* Q = Hop^2 - Hx^2 - Hy^2 < -num_q_eps (never clamped to 0) */
#define DSP_AZ_REASON_NUBT_Q_LOW_SENSITIVITY   (1ULL << 16) /* Small Q causes high NUBT sensitivity / boundary fold */
#define DSP_AZ_REASON_NUBT_UNCERTAINTY_HIGH    (1ULL << 17) /* NUBT propagated uncertainty exceeds limit */
#define DSP_AZ_REASON_NUBT_NO_REF              (1ULL << 18) /* No NUBT reference azimuth available */
#define DSP_AZ_REASON_NUBT_REF_STALE           (1ULL << 19) /* NUBT reference exceeded max age or max delta-MD */
#define DSP_AZ_REASON_NUBT_REF_TOO_FAR         (1ULL << 20) /* Both NUBT branches exceed max distance from reference */
#define DSP_AZ_REASON_NUBT_BRANCH_AMBIGUOUS    (1ULL << 21) /* Two distinct NUBT branches without confident advantage */
#define DSP_AZ_REASON_NUBT_HZ_SIGN_COINCIDENT  (1ULL << 22) /* Two NUBT branches coincide within angular resolution (sign(Hz) undetermined) */
#define DSP_AZ_REASON_SWITCH_CONFIRMING        (1ULL << 23) /* Alternative method awaiting N new frame confirmations */
#define DSP_AZ_REASON_SEQUENCE_JUMP_WARN       (1ULL << 24) /* Large circular azimuth change vs delta-MD (not smoothed) */
#define DSP_AZ_REASON_UNCERTAINTY_UNCALIBRATED (1ULL << 25) /* Pre-trial engineering uncertainty model, not certified CI */

/**
 * Configuration for magnetic azimuth correction & reliability (sizeof = 328 bytes, align = 8).
 * Explicitly separates numerical rounding epsilons from experimental physical tolerances (§7).
 */
typedef struct DspAzimuthConfig {
    uint32_t struct_version;                   /* DSP_AZIMUTH_ABI_VERSION (1) */
    int32_t  method_mode;                      /* DspAzimuthMethodMode */
    int32_t  require_static_mode;              /* 1 = drilling mode is hard fail; 0 = warning (REDUCED) */
    int32_t  require_confirmed_well_params;    /* 1 = unconfirmed defaults -> UNAVAILABLE; 0 -> REDUCED */
    int32_t  well_params_confirmed;            /* 1 = explicitly confirmed wellbore passport; 0 = defaults */
    int32_t  grid_convergence_sign;            /* -1 = Grid = True - Convergence (WITSML default); +1 = True + Convergence */
    int32_t  uncertainty_calibrated;           /* 0 = pre-trial engineering estimate; 1 = experimentally verified */
    int32_t  min_rel_pct;                      /* Minimum RM(1,4) reliability % for inclinometry vectors (default 55) */

    /* Reference geophysical parameters */
    double   ref_hop_nt;                       /* Reference geomagnetic field Hop, nT */
    double   ref_dip_deg;                      /* Reference magnetic dip, deg (-90..+90) */
    double   ref_dec_deg;                      /* Magnetic declination (East positive), deg */
    double   meridian_convergence_deg;         /* Meridian convergence (WITSML gridCorUsed), deg */
    double   ref_g_total;                      /* Reference gravity modulus, g (default 1.0) */

    /* Operator-provided NUBT reference azimuth (§1, §3) */
    int32_t  operator_ref_valid;               /* 1 if operator reference azimuth is set */
    int32_t  operator_ref_frame;               /* DspAzimuthRefFrame */
    double   operator_ref_az_deg;              /* Operator reference azimuth, deg */
    double   operator_ref_uncertainty_deg;     /* Initial 1-sigma uncertainty of operator reference, deg */
    double   operator_ref_md_m;                /* MD of operator reference (NaN if unknown) */
    int64_t  operator_ref_time_us;             /* Timestamp of operator reference (0 if unknown) */

    /* Input 1-sigma error model (pre-trial engineering defaults, §4, §7) */
    double   sigma_h_nt;                       /* Calibrated Hx/Hy/Hz 1-sigma error, nT */
    double   sigma_zu_deg;                     /* Inclination 1-sigma error, deg */
    double   sigma_otk_deg;                    /* Static toolface 1-sigma error, deg */
    double   sigma_hop_nt;                     /* Reference Hop 1-sigma error, nT */
    double   sigma_dip_deg;                    /* Reference Dip 1-sigma error, deg */
    double   sigma_dec_deg;                    /* Declination 1-sigma error, deg */
    double   sigma_conv_deg;                   /* Meridian convergence 1-sigma error, deg */
    double   input_corr_factor;                /* Conservative factor >= 1.0 accounting for correlated axis errors */

    /* Numerical rounding tolerances (strictly separate from physical tolerances, §2, §7) */
    double   num_denom_eps;                    /* Numerical zero guard for cos(ZU) / trig denominators (default 1e-9) */
    double   num_q_eps_nt2;                    /* Numerical rounding epsilon for Q around 0, nT^2 (default 1e-3) */

    /* Experimental physical, switching & branch-selection thresholds (§2, §3, §4, §7) */
    double   min_inclination_deg;              /* Vertical degeneracy boundary, deg (default 2.0) */
    double   std_warn_inclination_deg;         /* Overlap comparison start around 90 deg (default 70.0 -> 70..110) */
    double   working_uncertainty_deg;          /* Max uncertainty for VALID status, deg (default 1.5) */
    double   hard_uncertainty_deg;             /* Hard unsuitability ceiling for a method, deg (default 5.0) */
    double   switch_hysteresis_deg;            /* Uncertainty advantage required to switch methods, deg (default 0.35) */
    int32_t  switch_confirm_frames;            /* Distinct NEW valid frames to confirm method switch (default 2) */
    int32_t  reserved_pad0;                    /* Alignment padding (0) */
    double   nubt_branch_resolve_deg;          /* Angular resolution below which +/-sqrt(Q) coincide, deg (default 1.5) */
    double   nubt_max_ref_distance_deg;        /* Max allowed circular distance to reference, deg (default 35.0) */
    double   nubt_branch_margin_sigma;         /* Required advantage (d2 - d1) / sigma_cmp over second branch (default 2.0) */
    double   ref_max_age_sec;                  /* Max reference age before stale, s (default 3600.0) */
    double   ref_max_delta_md_m;               /* Max reference depth separation before stale, m (default 150.0) */
    double   ref_uncertainty_growth_deg_per_30m;/* Reference transfer uncertainty growth, deg per 30 m (default 3.0) */
    double   g_warn_tol_g;                     /* |G - G_ref| warning threshold, g (default 0.015) */
    double   g_hard_tol_g;                     /* |G - G_ref| hard fail threshold, g (default 0.050) */
    double   max_dls_az_deg_per_30m;           /* Continuity jump warning rate, deg per 30 m (default 15.0) */
    double   axial_h_warn_nt;                  /* |H_total - Hop| axial interference warning, nT (default 1500.0) */
    double   axial_dip_warn_deg;               /* |Dip_calc - refDip| axial interference warning, deg (default 2.0) */
} DspAzimuthConfig;

/**
 * Single telemetry frame observation fed into the azimuth correction evaluator (sizeof = 120 bytes, align = 8).
 */
typedef struct DspAzimuthObservation {
    int32_t  frame_number;
    int32_t  format_id;                        /* DspFrameFormat */
    int32_t  is_static_mode;                   /* 1 = static, 0 = drilling */
    int32_t  qual_stat;                        /* 0 = OK, 1 = error (ZBT-AMK convention) */
    int32_t  crc_valid;                        /* 1 = OK, 0 = bad, -1 = N/A */
    int32_t  fields_complete;                  /* 1 = ZU, OTKu, GMOD, Hx, Hy, Hz all decoded in THIS frame */
    int32_t  min_incl_rel_pct;                 /* Min RM(1,4) reliability % across inclinometry vectors */
    int32_t  sync_corr_pct;                    /* Sync preamble correlation % */
    int32_t  had_discontinuity;                /* 1 if overflow / gap / PGA transient affected this frame */
    int32_t  h_saturated;                      /* 1 if any H component hit 12-bit*2 rail */
    int32_t  hx_doubled;                       /* 1 if Hx doubling bit was set */
    int32_t  hy_doubled;                       /* 1 if Hy doubling bit was set */
    int32_t  hz_doubled;                       /* 1 if Hz doubling bit was set */
    int32_t  reserved_pad0;                    /* Alignment padding (0) */
    double   zu_deg;                           /* Inclination, deg */
    double   otk_stat_deg;                     /* Static highside toolface OTKu, deg */
    double   g_total;                          /* Transmitted G modulus, g (reconstructed Gx/Gy/Gz NOT independent) */
    double   hx_nt;                            /* Calibrated Hx, nT */
    double   hy_nt;                            /* Calibrated Hy, nT */
    double   hz_nt;                            /* Calibrated Hz, nT */
    double   measured_depth_m;                 /* Sensor MD, m (NaN if unknown) */
    int64_t  timestamp_us;                     /* Observation timestamp, us (0 if unknown) */
} DspAzimuthObservation;

/**
 * Full diagnostic & operational output of magnetic azimuth correction (sizeof = 368 bytes, align = 8).
 * Unavailable angles are explicitly NaN (never silently substituted with another frame or stale result).
 */
typedef struct DspAzimuthResult {
    int32_t  status;                           /* DspAzimuthStatus */
    int32_t  active_method;                    /* DspAzimuthMethod */
    int32_t  requested_mode;                   /* DspAzimuthMethodMode */
    int32_t  config_version;                   /* Monotonic config version counter */
    uint64_t reason_flags;                     /* Bitmask of DSP_AZ_REASON_* */
    int32_t  frame_number;
    int32_t  uncertainty_calibrated;           /* 0 = pre-trial estimate, 1 = calibrated */
    int64_t  timestamp_us;
    double   measured_depth_m;                 /* NaN if unavailable */

    /* Independent azimuth outputs in [0, 360) or NaN (NEVER cross-substituted) */
    double   raw_mag_az_deg;                   /* Raw magnetic azimuth (independent of correction) */
    double   corr_mag_az_deg;                  /* Selected corrected magnetic azimuth */
    double   true_az_deg;                      /* Geographic true azimuth */
    double   grid_az_deg;                      /* Grid azimuth (with meridian convergence) */
    double   uncertainty_deg;                  /* Propagated 1-sigma uncertainty of active azimuth */

    /* Standard method candidate */
    int32_t  std_available;
    int32_t  std_suitable;
    double   std_mag_az_deg;
    double   std_uncertainty_deg;
    double   std_denom_abs;                    /* |cos(ZU)| */
    uint64_t std_reason_flags;

    /* NUBT method candidate (both +/-sqrt(Q) branches preserved) */
    int32_t  nubt_available;
    int32_t  nubt_suitable;
    int32_t  nubt_selected_sign;               /* +1, -1, or 0 if unresolved/coincident/ambiguous */
    int32_t  nubt_hz_sign_determined;          /* 1 = sign(Hz) resolved, 0 = coincident or ambiguous */
    double   nubt_q_nt2;                       /* Signed Q = Hop^2 - Hx^2 - Hy^2 (never clamped) */
    double   nubt_branch_pos_mag_deg;
    double   nubt_branch_neg_mag_deg;
    double   nubt_branch_pos_true_deg;
    double   nubt_branch_neg_true_deg;
    double   nubt_branch_pos_grid_deg;
    double   nubt_branch_neg_grid_deg;
    double   nubt_branch_pos_uncert_deg;
    double   nubt_branch_neg_uncert_deg;
    double   nubt_branch_separation_deg;       /* |wrap180(pos - neg)| */
    double   nubt_uncertainty_deg;
    uint64_t nubt_reason_flags;

    /* Reference used for NUBT branch selection */
    int32_t  ref_origin_used;                  /* DspAzimuthRefOrigin */
    int32_t  ref_frame_used;                   /* DspAzimuthRefFrame */
    double   ref_az_used_mag_deg;
    double   ref_effective_uncertainty_deg;
    double   ref_delta_md_m;
    double   ref_age_sec;
    double   ref_dist_pos_deg;
    double   ref_dist_neg_deg;

    /* Previous good result preserved separately with its original timestamp & MD (§5, §6) */
    int32_t  has_last_good;
    int32_t  last_good_method;
    int32_t  last_good_status;
    int32_t  last_good_frame_number;
    int64_t  last_good_timestamp_us;
    double   last_good_md_m;
    double   last_good_mag_az_deg;
    double   last_good_true_az_deg;
    double   last_good_grid_az_deg;
    double   last_good_uncertainty_deg;

    /* Hysteresis / transition confirmation diagnostics (§2) */
    int32_t  pending_switch_method;            /* DspAzimuthMethod */
    int32_t  pending_switch_count;             /* Confirmed distinct new frames accumulated */
} DspAzimuthResult;

typedef struct DspAzimuthEvaluator DspAzimuthEvaluator;

/** Populate DspAzimuthConfig with safe pre-trial engineering defaults. */
DSPCORE_API void DSPCORE_CALL dsp_azimuth_config_default_v1(DspAzimuthConfig* cfg);

/** Configure azimuth correction & reliability engine on a live DspEngine instance. */
DSPCORE_API int32_t DSPCORE_CALL dsp_set_azimuth_config_v1(DspEngine* engine, const DspAzimuthConfig* cfg);

/** Update current measured depth (m, NaN if unknown) and timestamp (us) context for live frames. */
DSPCORE_API int32_t DSPCORE_CALL dsp_set_azimuth_context_v1(
    DspEngine* engine,
    double measured_depth_m,
    int64_t timestamp_us
);

/** Copy latest azimuth correction & reliability evaluation snapshot from a DspEngine. */
DSPCORE_API int32_t DSPCORE_CALL dsp_get_azimuth_result_v1(
    const DspEngine* engine,
    DspAzimuthResult* out_result
);

/** Reset azimuth switching/reference state on a DspEngine (optionally keeping last_good). */
DSPCORE_API int32_t DSPCORE_CALL dsp_reset_azimuth_state_v1(DspEngine* engine, int32_t clear_last_good);

/** Standalone stateful evaluator API for deterministic unit/replay/trial verification. */
DSPCORE_API DspAzimuthEvaluator* DSPCORE_CALL dsp_azimuth_eval_create_v1(const DspAzimuthConfig* cfg);
DSPCORE_API void DSPCORE_CALL dsp_azimuth_eval_destroy_v1(DspAzimuthEvaluator* eval);
DSPCORE_API int32_t DSPCORE_CALL dsp_azimuth_eval_configure_v1(
    DspAzimuthEvaluator* eval,
    const DspAzimuthConfig* cfg
);
DSPCORE_API int32_t DSPCORE_CALL dsp_azimuth_eval_process_v1(
    DspAzimuthEvaluator* eval,
    const DspAzimuthObservation* obs,
    DspAzimuthResult* out_result
);
DSPCORE_API int32_t DSPCORE_CALL dsp_azimuth_eval_reset_v1(
    DspAzimuthEvaluator* eval,
    int32_t clear_last_good
);

/* ============================================================================
 * Context-Aware RM(1,4) Decoding Analysis (RM_CONTEXT_DECODING_SPEC v0.1)
 * Strictly Additive C ABI — OFF/MONITOR only; never alters standard outputs.
 * ============================================================================ */

#define DSP_RM_CONTEXT_ABI_VERSION 1u
#define DSP_RM_CTX_MAX_CANDIDATES  4
#define DSP_RM_CTX_ZU_WORDS        4 /* [0]=ZU_H, [1]=ZU_L, [2]=VIBR_H, [3]=HX_H (QUAL_STAT) */

typedef enum DspRmContextMode {
    DSP_RM_CTX_MODE_OFF     = 0, /* Default: disabled, zero impact on standard path */
    DSP_RM_CTX_MODE_MONITOR = 1  /* Parallel diagnostic analysis only (applied is always 0) */
} DspRmContextMode;

typedef enum DspRmContextStatus {
    DSP_RM_CTX_STATUS_DIRECT    = 0, /* Standard result supported */
    DSP_RM_CTX_STATUS_RECOVERED = 1, /* Alternative confirmed by rules (proposal only in MONITOR) */
    DSP_RM_CTX_STATUS_AMBIGUOUS = 2, /* Multiple plausible hypotheses or source conflict */
    DSP_RM_CTX_STATUS_REJECTED  = 3, /* Mandatory checks failed */
    DSP_RM_CTX_STATUS_PREDICTED = 4  /* History-only estimate (not a decoded measurement) */
} DspRmContextStatus;

/* Bitmask reason codes (uint64_t) per RM_CONTEXT_DECODING_SPEC §5.2 */
#define DSP_RM_CTX_REASON_NONE                (0ULL)
#define DSP_RM_CTX_REASON_UNSUPPORTED_FORMAT  (1ULL << 0)
#define DSP_RM_CTX_REASON_NO_HISTORY          (1ULL << 1)
#define DSP_RM_CTX_REASON_NO_MD               (1ULL << 2)
#define DSP_RM_CTX_REASON_NO_CANDIDATES       (1ULL << 3)
#define DSP_RM_CTX_REASON_BAD_QUAL_STAT       (1ULL << 4)
#define DSP_RM_CTX_REASON_SHARED_BITS         (1ULL << 5)
#define DSP_RM_CTX_REASON_WEAK_SIGNAL         (1ULL << 6)
#define DSP_RM_CTX_REASON_TIMING_ONLY         (1ULL << 7)
#define DSP_RM_CTX_REASON_HISTORY_CONFLICT    (1ULL << 8)
#define DSP_RM_CTX_REASON_STALE_REFERENCE     (1ULL << 9)
#define DSP_RM_CTX_REASON_LOW_GAP             (1ULL << 10)
#define DSP_RM_CTX_REASON_DISCONTINUITY       (1ULL << 11)
#define DSP_RM_CTX_REASON_NO_COMPETITOR       (1ULL << 12)
#define DSP_RM_CTX_REASON_CONSECUTIVE_LIMIT   (1ULL << 13)
#define DSP_RM_CTX_REASON_SHIFT_REINIT        (1ULL << 14)
#define DSP_RM_CTX_REASON_ZU_SENTINEL         (1ULL << 15)
#define DSP_RM_CTX_REASON_HIGH_RESIDUAL       (1ULL << 16)
#define DSP_RM_CTX_REASON_INCOMPLETE_WORDS    (1ULL << 17)
#define DSP_RM_CTX_REASON_STD_INELIGIBLE      (1ULL << 18)

/**
 * Configuration for RM context decoding analysis (sizeof = 176 bytes, align = 8).
 */
typedef struct DspRmContextConfig {
    uint32_t struct_version;              /* DSP_RM_CONTEXT_ABI_VERSION (1) */
    int32_t  mode;                        /* DspRmContextMode (default OFF) */
    int32_t  top_k;                       /* Top-K templates refined per word (1..4, default 4) */
    int32_t  history_capacity;            /* Reference ring buffer size (default 32) */
    int32_t  use_trend;                   /* 0 = last ref Z_ref; 1 = robust median slope k */
    int32_t  allow_same_frame_reprocess;  /* 0 = ignore duplicate frame_number for history */
    int32_t  confirm_shift_frames;        /* Distinct strong frames to re-init after real turn (default 3) */
    int32_t  max_consecutive_proposals;   /* Max proposals before pausing until direct confirm (default 3) */

    double   min_signal_b1;               /* Minimum signal floor (default 0.35) */
    double   strong_b1;                   /* Confident word b1 threshold (default 0.85) */
    double   strong_margin;               /* Confident word b1 - b2 threshold (default 0.25) */
    double   medium_b1;                   /* Medium word b1 threshold (default 0.65) */
    double   medium_margin;               /* Medium word b1 - b2 threshold (default 0.15) */
    double   max_delta_from_leader;       /* Max drop from word leader for alternatives (default 0.15) */
    double   sigma_r;                     /* Correlation penalty scale (default 0.05) */
    double   sigma_z_min_deg;             /* Positive lower floor for sigma_Z (default 0.20) */
    double   sigma_z_init_deg;            /* Initial sigma_Z with few history points (default 0.50) */
    double   w_hist;                      /* Experimental history penalty weight (default 1.0) */
    double   history_cap;                 /* Upper cap on J_hist (default 9.0) */
    double   min_gap;                     /* Min J_second - J_first and J_std - J_best (default 1.0) */
    double   max_residual;                /* Max |e_Z| for proposing recovery (default 3.0) */
    double   ref_max_age_sec;             /* Max reference age before stale, s (default 1800.0; <=0 disables age carry across skips) */
    double   ref_max_delta_md_m;          /* Max reference MD distance before stale, m (default 60.0) */
    double   min_trend_dmd_m;             /* Minimum delta-MD to include slope pair (default 2.0) */
    double   sigma_z_growth_deg_per_30m;  /* Uncertainty growth with MD distance (default 1.5) */
    double   sigma_z_growth_deg_per_min;  /* Uncertainty growth with elapsed time (default 0.10) */
} DspRmContextConfig;

/**
 * One refined RM(1,4) template candidate for a single logical word (sizeof = 48 bytes, align = 8).
 */
typedef struct DspRmCandidate {
    int32_t  template_id;                 /* 0..15 */
    int32_t  code_5bit;                   /* template_id | (refined_corr < 0 ? 16 : 0) */
    int32_t  shift_virt;                  /* Refined offset relative to nominal, virtual samples */
    int32_t  rank;                        /* 0-based rank after uniform refinement */
    double   nominal_corr;                /* Signed exact double correlation at nominal offset */
    double   refined_corr;                /* Signed exact double correlation at refined offset */
    double   abs_refined_corr;            /* |refined_corr| in [0, 1] */
    double   gap_from_leader;             /* b1 - abs_refined_corr */
} DspRmCandidate;

/**
 * All exact candidate statistics for one logical word (sizeof = 248 bytes, align = 8).
 */
typedef struct DspRmWordCandidates {
    int32_t        logical_kod;           /* Logical vector index in frame */
    int32_t        present;               /* 1 if word was decoded with finite positive energy */
    int32_t        std_code_5bit;         /* Standard decoder winner code (0..31) */
    int32_t        signal_leader_code;    /* Winner after uniform refinement of top-K templates */
    int32_t        eff_ig;                /* Half-window used for refinement (0 = nominal only) */
    int32_t        candidate_count;       /* Number of valid entries in candidates[] (0..4) */
    double         energy;                /* Centered signal energy at nominal position */
    double         b1;                    /* Best refined |R| in [0, 1] */
    double         b2;                    /* Second-best refined |R| in [0, 1] */
    double         std_refined_corr;      /* Signed refined correlation of standard winner */
    DspRmCandidate candidates[DSP_RM_CTX_MAX_CANDIDATES];
} DspRmWordCandidates;

/**
 * Complete frame observation for standalone RM context evaluation (sizeof = 1056 bytes, align = 8).
 */
typedef struct DspRmContextObservation {
    int32_t             frame_number;
    int32_t             format_id;            /* DspFrameFormat */
    int32_t             segment_id;           /* Monotonic segment ID (changes on gap/reset/reconfig) */
    int32_t             is_static_mode;
    int32_t             sync_corr_pct;
    int32_t             had_discontinuity;    /* 1 if overflow/gap/PGA reset affected stream */
    int32_t             md_valid;             /* 1 if measured_depth_m is valid sensor MD */
    int32_t             has_override_pred;    /* 1 for deterministic unit tests supplying Z_pred/sigma_Z */
    int64_t             timestamp_us;
    double              measured_depth_m;     /* Sensor MD (m) or NaN */
    double              override_z_pred_deg;  /* Used only when has_override_pred == 1 */
    double              override_sigma_z_deg; /* Used only when has_override_pred == 1 */
    DspRmWordCandidates words[DSP_RM_CTX_ZU_WORDS]; /* [0]=ZU_H, [1]=ZU_L, [2]=VIBR_H, [3]=HX_H */
} DspRmContextObservation;

/**
 * Full diagnostic report of RM context analysis for one frame (sizeof = 1216 bytes, align = 8).
 */
typedef struct DspRmContextResult {
    int32_t             status;               /* DspRmContextStatus */
    int32_t             mode;                 /* DspRmContextMode */
    int32_t             proposed;             /* 1 if alternative code proposed (RECOVERED) */
    int32_t             applied;              /* Always 0 in OFF and MONITOR */
    int32_t             frame_number;
    int32_t             format_id;
    int32_t             segment_id;
    int32_t             config_version;
    uint64_t            reason_flags;         /* Bitmask of DSP_RM_CTX_REASON_* */
    int64_t             timestamp_us;
    double              measured_depth_m;
    int32_t             md_valid;
    int32_t             qual_stat;            /* 0 = OK, 1 = downhole static error */
    int32_t             timing_changed_leader;/* 1 if uniform refinement changed leader before history */
    int32_t             valid_hypotheses_count;
    int32_t             excluded_shared_bits_count;
    int32_t             consecutive_proposals;
    int32_t             ref_frame_number;     /* -1 if no reference history */
    int32_t             history_count;        /* Number of confirmed points in reference ring */
    double              std_zu_deg;           /* Standard decoded ZU (always preserved) */
    double              signal_zu_deg;        /* ZU from uniformly refined signal leaders */
    double              context_zu_deg;       /* Context-selected ZU (NaN if REJECTED/AMBIGUOUS without pick) */
    double              z_pred_deg;           /* History forecast Z_pred (NaN if no history) */
    double              sigma_z_deg;          /* Effective sigma_Z used (NaN if no history) */
    double              ref_md_m;             /* MD of reference point (NaN if unknown) */
    double              ref_age_sec;          /* Age of reference point (NaN if unknown) */
    double              j_std;                /* Total penalty J of standard combination (NaN if ineligible) */
    double              j_best;               /* Best hypothesis total penalty J */
    double              j_second;             /* Second distinct physical result penalty J (NaN if none) */
    double              gap;                  /* j_second - j_best (NaN if no competitor) */
    double              j_rm_best;            /* Signal term J_RM of best hypothesis */
    double              j_hist_best;          /* History term J_hist of best hypothesis */
    double              residual_z;           /* e_Z = (Z_best - Z_pred) / sigma_Z */
    double              effective_w_hist;     /* Actual W_hist after consecutive-proposal decay */
    uint8_t             std_codes[4];         /* [ZU_H, ZU_L, VIBR_H, HX_H] standard codes */
    uint8_t             signal_codes[4];      /* [ZU_H, ZU_L, VIBR_H, HX_H] refined leader codes */
    uint8_t             context_codes[4];     /* [ZU_H, ZU_L, VIBR_H, HX_H] context-selected codes */
    uint8_t             reserved_pad[4];
    DspRmWordCandidates words[DSP_RM_CTX_ZU_WORDS];
} DspRmContextResult;

typedef struct DspRmContextEvaluator DspRmContextEvaluator;

/** Populate DspRmContextConfig with default OFF + §5.1/§3.3 parameters. */
DSPCORE_API void DSPCORE_CALL dsp_rm_context_config_default_v1(DspRmContextConfig* cfg);

/** Configure RM context analysis mode/profile on a live DspEngine instance. */
DSPCORE_API int32_t DSPCORE_CALL dsp_set_rm_context_config_v1(DspEngine* engine, const DspRmContextConfig* cfg);

/** Update current sensor MD and timestamp context for RM context analysis. */
DSPCORE_API int32_t DSPCORE_CALL dsp_set_rm_context_frame_context_v1(
    DspEngine* engine,
    double measured_depth_m,
    int32_t md_valid,
    int64_t timestamp_us
);

/**
 * Pop the oldest unread RM context result from DspEngine's per-frame queue
 * so multi-frame bursts in dsp_push_samples never lose intermediate frames (§6).
 * Returns DSP_OK if a result was popped, DSP_ERR_NOT_FOUND if the queue is empty.
 */
DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_take_result_v1(
    DspEngine* engine,
    DspRmContextResult* out_result
);

/** Peek the latest RM context result snapshot without removing queued items. */
DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_get_last_result_v1(
    const DspEngine* engine,
    DspRmContextResult* out_result
);

/** Reset RM context reference history and queued results on a DspEngine. */
DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_reset_v1(DspEngine* engine);

/** Standalone stateful RM context evaluator API for deterministic tests and archive replay. */
DSPCORE_API DspRmContextEvaluator* DSPCORE_CALL dsp_rm_context_eval_create_v1(const DspRmContextConfig* cfg);
DSPCORE_API void DSPCORE_CALL dsp_rm_context_eval_destroy_v1(DspRmContextEvaluator* eval);
DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_eval_configure_v1(
    DspRmContextEvaluator* eval,
    const DspRmContextConfig* cfg
);
DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_eval_process_v1(
    DspRmContextEvaluator* eval,
    const DspRmContextObservation* obs,
    DspRmContextResult* out_result
);
DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_eval_reset_v1(DspRmContextEvaluator* eval);

#ifdef __cplusplus
}
#endif

#endif /* DSP_CORE_API_H */
