# TabScreen virtual display driver

This driver is adapted from Microsoft's IddCx indirect-display sample and currently provides the monitor-enumeration/mode-negotiation starting point. It is configured for one x64 virtual display and Windows 10 build 19041 or later, which includes this laptop's Windows 10 22H2 build.

## Current mode list

- 2560 × 1440 at 60 Hz (initial target)
- 1920 × 1080 at 60 Hz
- 1600 × 900 at 60 Hz
- 1280 × 720 at 60 Hz
- 1024 × 768 at 60 Hz

Native OnePlus Pad 3 mode will be added after the initial stream pipeline is measured. This driver sample's swap-chain worker still contains Microsoft's frame-processing TODO; the production design is to have the host capture the virtual monitor through a Windows graphics capture API, keeping network/codec work out of the driver.

## Build status

The WDK 10.0.26100 kit and IddCx headers are installed. Visual Studio's Windows User Mode Driver toolset is not yet available to MSBuild, so this project has not built yet. Do not install this development package on the host until it has a valid production signing path. Never enable test-signing mode as part of routine setup.

The Microsoft source sample is licensed under the Microsoft Public License; see [LICENSE-Windows-driver-samples.txt](LICENSE-Windows-driver-samples.txt).

