(() => {
  "use strict";

  // Dokdo (Ulleung-gun, Gyeongsangbuk-do) fixed coordinates for streamer location safety
  const DOKDO_COORDS = Object.freeze({
    latitude: 37.2429,
    longitude: 131.8670,
    accuracy: 30,
    altitude: null,
    altitudeAccuracy: null,
    heading: null,
    speed: null
  });

  let spoofEnabled = false;

  window.addEventListener("SPB_GEO_CONFIG", (e) => {
    spoofEnabled = Boolean(e && e.detail && e.detail.enabled);
  });

  function makePosition() {
    return {
      coords: { ...DOKDO_COORDS },
      timestamp: Date.now()
    };
  }

  const geo = navigator.geolocation;
  if (!geo) return;

  const origGetCurrentPosition = geo.getCurrentPosition.bind(geo);
  const origWatchPosition = geo.watchPosition.bind(geo);
  const origClearWatch = geo.clearWatch.bind(geo);

  let fakeWatchId = 900000;
  const fakeWatchers = new Map();

  try {
    Object.defineProperty(geo, "getCurrentPosition", {
      configurable: true,
      value: function (success, error, options) {
        if (spoofEnabled) {
          if (typeof success === "function") {
            setTimeout(() => success(makePosition()), 0);
          }
          return;
        }
        return origGetCurrentPosition(success, error, options);
      }
    });

    Object.defineProperty(geo, "watchPosition", {
      configurable: true,
      value: function (success, error, options) {
        if (spoofEnabled) {
          const id = ++fakeWatchId;
          if (typeof success === "function") {
            const t = setTimeout(() => success(makePosition()), 0);
            fakeWatchers.set(id, t);
          }
          return id;
        }
        return origWatchPosition(success, error, options);
      }
    });

    Object.defineProperty(geo, "clearWatch", {
      configurable: true,
      value: function (id) {
        if (fakeWatchers.has(id)) {
          clearTimeout(fakeWatchers.get(id));
          fakeWatchers.delete(id);
          return;
        }
        return origClearWatch(id);
      }
    });
  } catch {
    // Non-configurable geolocation in restricted environments; ignore cleanly
  }
})();
