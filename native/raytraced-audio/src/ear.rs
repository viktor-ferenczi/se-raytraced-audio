//! The ear's adaptation, with a range the player sets.
//!
//! omg-audio's own ear (`Mixer::set_ear`) is kept off. It lifts quiet scenes
//! by up to 24 dB and plays even ordinary ones 5 dB up, and in a long silence
//! the level it is adapted to sinks to about -90 dB SPL. It climbs back at
//! 10 dB a second, so the sounds after a silence play up to 24 dB too loud
//! for ten seconds or more.
//!
//! This stage follows the same scene level, which the mixer still measures
//! before its limiter with its ear off (`Mixer::ear`), and plays the mix with
//! a gain from `-max_cut_db` to `+max_boost_db`. Between `QUIET_DB` and
//! `LOUD_DB` the gain is 0 dB, so ordinary scenes play at their own level.

/// The comfortable band (dB SPL, the engine's calibration): nothing adapts
/// inside it. Above it a level change plays at `SHARE` of its size (cut),
/// below it quiet scenes come up at the same share (boost). omg-audio's
/// values.
pub const QUIET_DB: f32 = 50.0;
pub const LOUD_DB: f32 = 80.0;
const SHARE: f32 = 0.5;

/// The adapted level follows the scene up within ~0.6 s, at most 10 dB a
/// second (the ear adapts to a loud place, not to a shot: the engine's
/// limiter takes the shot), and back down within ~8 s. omg-audio's values.
const UP_S: f32 = 0.6;
const UP_DB_S: f32 = 10.0;
const DOWN_S: f32 = 8.0;

/// The gain glides to its target within ~10 ms.
const GAIN_S: f32 = 0.01;

/// Output peaks are kept under this while the stage boosts.
const LIMIT: f32 = 0.9;

pub struct Ear {
    on: bool,
    max_cut_db: f32,
    max_boost_db: f32,
    /// The level the ear is adapted to (dB SPL).
    adapt_db: f32,
    gain: f32,
    peak: f32,
    sample_rate: f32,
}

impl Ear {
    pub fn new(sample_rate: f32) -> Self {
        Self {
            on: false,
            max_cut_db: 0.0,
            max_boost_db: 0.0,
            adapt_db: LOUD_DB,
            gain: 1.0,
            peak: 0.0,
            sample_rate,
        }
    }

    pub fn set(&mut self, on: bool, max_cut_db: f32, max_boost_db: f32) {
        self.on = on;
        self.max_cut_db = max_cut_db.clamp(0.0, 60.0);
        self.max_boost_db = max_boost_db.clamp(0.0, 30.0);
    }

    /// The gain it plays at now (dB).
    #[cfg(test)]
    pub fn gain_db(&self) -> f32 {
        20.0 * self.gain.log10()
    }

    /// The gain for an adapted level (dB).
    fn target_db(&self, adapt_db: f32) -> f32 {
        if !self.on {
            0.0
        } else if adapt_db > LOUD_DB {
            (-SHARE * (adapt_db - LOUD_DB)).max(-self.max_cut_db)
        } else if adapt_db < QUIET_DB {
            (SHARE * (QUIET_DB - adapt_db)).min(self.max_boost_db)
        } else {
            0.0
        }
    }

    /// Plays a block of the mix through the ear. `level_db`: the scene's
    /// short-term level now (dB SPL, before the engine's limiter).
    pub fn process(&mut self, level_db: f32, l: &mut [f32], r: &mut [f32]) {
        let dt = l.len() as f32 / self.sample_rate;
        let k = |tau: f32| 1.0 - (-dt / tau).exp();
        self.adapt_db += if level_db > self.adapt_db {
            (k(UP_S) * (level_db - self.adapt_db)).min(UP_DB_S * dt)
        } else {
            k(DOWN_S) * (level_db - self.adapt_db)
        };
        // Below the level where the boost reaches its cap the adapted level
        // changes nothing. Kept from sinking further, it is back in the band
        // within seconds after a silence.
        self.adapt_db = self.adapt_db.max(QUIET_DB - self.max_boost_db / SHARE);
        let target = 10f32.powf(self.target_db(self.adapt_db) / 20.0);
        let glide = 1.0 - (-1.0 / (GAIN_S * self.sample_rate)).exp();
        let attack = 1.0 - (-1.0 / (0.001 * self.sample_rate)).exp();
        let release = (-1.0 / (0.2 * self.sample_rate)).exp();
        for (a, b) in l.iter_mut().zip(r.iter_mut()) {
            self.gain += glide * (target - self.gain);
            let (x, y) = (*a * self.gain, *b * self.gain);
            if self.gain <= 1.0 {
                (*a, *b) = (x, y);
                continue;
            }
            // boosting: a limiter like the engine's, then a hard stop
            let p = x.abs().max(y.abs());
            self.peak = if p > self.peak {
                self.peak + attack * (p - self.peak)
            } else {
                self.peak * release + p * (1.0 - release)
            };
            let lim = if self.peak > LIMIT {
                LIMIT / self.peak
            } else {
                1.0
            };
            *a = (x * lim).clamp(-1.0, 1.0);
            *b = (y * lim).clamp(-1.0, 1.0);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SR: f32 = 48_000.0;

    /// Runs `seconds` of a scene at `level_db` through the ear in 256-frame
    /// blocks and returns the gain it ends at (dB).
    fn run(ear: &mut Ear, level_db: f32, seconds: f32) -> f32 {
        let (mut l, mut r) = (vec![0f32; 256], vec![0f32; 256]);
        for _ in 0..(seconds * SR / 256.0) as usize {
            l.fill(0.1);
            r.fill(0.1);
            ear.process(level_db, &mut l, &mut r);
        }
        ear.gain_db()
    }

    #[test]
    fn off_plays_at_unity() {
        let mut ear = Ear::new(SR);
        for level in [-90.0, 60.0, 110.0] {
            assert!(run(&mut ear, level, 3.0).abs() < 0.01);
        }
    }

    #[test]
    fn cut_only_never_raises() {
        let mut ear = Ear::new(SR);
        ear.set(true, 12.0, 0.0);
        assert!(run(&mut ear, -90.0, 60.0).abs() < 0.01, "silence");
        assert!(run(&mut ear, 65.0, 10.0).abs() < 0.01, "ordinary scene");
        let loud = run(&mut ear, 110.0, 10.0);
        assert!(
            (loud + 12.0).abs() < 0.1,
            "loud scene cut to the range: {loud}"
        );
        assert!(
            run(&mut ear, 90.0, 30.0) < -4.0,
            "still cut in a loud place"
        );
    }

    #[test]
    fn boost_comes_back_quickly_after_silence() {
        let mut ear = Ear::new(SR);
        ear.set(true, 30.0, 12.0);
        let quiet = run(&mut ear, -90.0, 60.0);
        assert!((quiet - 12.0).abs() < 0.1, "silence: {quiet}");
        // from the floor (26 dB) a 70 dB scene is in the band within ~3.5 s
        let after = run(&mut ear, 70.0, 3.5);
        assert!(after.abs() < 0.5, "3.5 s after the silence: {after}");
    }

    #[test]
    fn boost_keeps_peaks_under_full_scale() {
        let mut ear = Ear::new(SR);
        ear.set(true, 0.0, 24.0);
        run(&mut ear, -90.0, 30.0);
        let (mut l, mut r) = (vec![0.7f32; 4800], vec![-0.7f32; 4800]);
        ear.process(-90.0, &mut l, &mut r);
        let peak = l.iter().chain(&r).fold(0f32, |m, x| m.max(x.abs()));
        assert!(peak <= 1.0, "peak {peak}");
    }
}
