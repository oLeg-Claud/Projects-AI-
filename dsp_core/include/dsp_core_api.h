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
    int32_t  peak_offset_ig;   /* Best offset inside [-iG, +iG) */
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

#ifdef __cplusplus
}
#endif

#endif /* DSP_CORE_API_H */
