#ifndef DSP_AZIMUTH_CORRECTOR_HPP
#define DSP_AZIMUTH_CORRECTOR_HPP

#include "../include/dsp_core_api.h"

namespace dsp {

/* ============================================================================
 * Magnetic Azimuth Correction & Reliability Engine (AZIMUTH_CORRECTION_SPEC v1.1)
 *
 * Documented Calibration, Coordinate System, Units & Sign Conventions (§1):
 * - Magnetometer Calibration Place & Version:
 *     Full 3-axis magnetometer calibration (bias, scale, non-orthogonality,
 *     temperature compensation) is performed DOWNHOLE in the ZTS inclinometer
 *     firmware prior to 12-bit wire encoding (ZBT-AMK grand_zap2.c).
 *     Surface DspCore applies ONLY wire unpacking (40 nT/LSB, per-axis x2
 *     doubling bit) and NEVER re-applies magnetometer calibration or ground
 *     receiver PGA gain scaling (§1, §6).
 * - Tool Coordinate System & Units:
 *     Hx, Hy, Hz [nT] in right-handed tool frame consistent with KORDAT2k.cpp:
 *       gx_u = -sin(ZU)*cos(OTKu), gy_u = +sin(ZU)*sin(OTKu), gz_u = cos(ZU).
 *     ZU [deg] in [0, 180] (0 = vertical down, 90 = horizontal).
 *     OTKu [deg] in [0, 360) (highside static gravity toolface).
 *     G_total [g] is the transmitted scalar GMOD (1 + raw/4096). Reconstructed
 *     Gx, Gy, Gz are NOT treated as independent 3-axis accelerometer sensors.
 *     QUAL_STAT (ZBT-AMK): 0 = OK / good static quality, 1 = error / bad.
 * - Geodetic Reference Frames & Sign Conventions:
 *     Magnetic North -> True North:  Az_true = wrap360(Az_mag + ref_dec_deg)
 *       (ref_dec_deg positive East).
 *     True North -> Grid North:      Az_grid = wrap360(Az_true + sign * conv)
 *       (default grid_convergence_sign = -1: WITSML/ISCWSA Grid = True - conv;
 *        optional +1 for additive signed grid correction).
 * - Uncertainty Model (§4, §7):
 *     Pre-trial engineering defaults (uncertainty_calibrated = 0) are
 *     propagated via finite-difference perturbations with correlation factor
 *     input_corr_factor >= 1.0 and MUST NOT be labeled as certified confidence
 *     intervals until experimental validation against an independent reference.
 * ============================================================================ */

double azimuth_wrap360(double deg);
double azimuth_wrap180(double deg);
double azimuth_circ_dist(double a_deg, double b_deg);

void azimuth_config_default(DspAzimuthConfig* cfg);

class AzimuthCorrector {
public:
    AzimuthCorrector();

    void configure(const DspAzimuthConfig& cfg);
    const DspAzimuthConfig& config() const { return cfg_; }
    int32_t config_version() const { return config_version_; }

    /**
     * Evaluate a single telemetry observation and update state machine
     * (method hysteresis, confirmation counter, carried NUBT reference, last_good).
     */
    void process(const DspAzimuthObservation& obs, DspAzimuthResult& out);

    /**
     * Manual PGA change (§6): clears any pending transition confirmation while
     * preserving last_good with its original timestamp/MD and without re-emitting it.
     */
    void on_pga_change();

    /** Full reset of switching & reference state (optionally clearing last_good). */
    void reset(bool clear_last_good);

    const DspAzimuthResult& last_result() const { return last_result_; }
    bool has_result() const { return has_result_; }

private:
    struct CarriedReference {
        bool    valid{false};
        double  mag_az_deg{0.0};
        double  uncertainty_deg{0.0};
        double  md_m{0.0};
        int64_t timestamp_us{0};
        int32_t frame_number{-1};
        int32_t chained_nubt_steps{0};
    };

    struct LastGoodSnapshot {
        bool    valid{false};
        int32_t method{DSP_AZ_METHOD_NONE};
        int32_t status{DSP_AZ_STATUS_UNAVAILABLE};
        int32_t frame_number{-1};
        int64_t timestamp_us{0};
        double  md_m{0.0};
        double  mag_az_deg{0.0};
        double  true_az_deg{0.0};
        double  grid_az_deg{0.0};
        double  uncertainty_deg{0.0};
    };

    DspAzimuthConfig cfg_{};
    int32_t          config_version_{1};

    /* Method switching hysteresis & multi-frame confirmation state (§2) */
    int32_t          active_method_state_{DSP_AZ_METHOD_NONE};
    int32_t          pending_switch_method_{DSP_AZ_METHOD_NONE};
    int32_t          pending_switch_count_{0};
    int32_t          last_frame_number_{-1};
    int64_t          last_timestamp_us_{0};

    CarriedReference prev_ref_{};
    LastGoodSnapshot last_good_{};
    DspAzimuthResult last_result_{};
    bool             has_result_{false};

    void populate_last_good(DspAzimuthResult& res) const;
    double to_true(double mag_deg) const;
    double to_grid(double true_deg) const;
    double ref_to_mag(double ref_az_deg, int32_t frame) const;
};

} // namespace dsp

#endif /* DSP_AZIMUTH_CORRECTOR_HPP */
