import Foundation
import IOKit.pwr_mgt

/// Prevents idle display sleep and screensaver while an extended display session is active.
/// Does NOT block physical lid close or manual Sleep. Idempotent and strictly released on teardown.
public final class SleepPreventionGuard {
    private var assertionID: IOPMAssertionID = 0
    private var activityToken: NSObjectProtocol?
    private let lock = NSLock()

    public var isActive: Bool {
        lock.lock()
        defer { lock.unlock() }
        return assertionID != 0 || activityToken != nil
    }

    public init() {}

    deinit {
        release()
    }

    public func acquire(reason: String = "SideSpan active extended display session") {
        lock.lock()
        defer { lock.unlock() }
        if assertionID == 0 {
            var id: IOPMAssertionID = 0
            let rc = IOPMAssertionCreateWithName(
                kIOPMAssertionTypePreventUserIdleDisplaySleep as CFString,
                IOPMAssertionLevel(kIOPMAssertionLevelOn),
                reason as CFString,
                &id
            )
            if rc == kIOReturnSuccess {
                assertionID = id
            }
        }
        if activityToken == nil {
            activityToken = ProcessInfo.processInfo.beginActivity(
                options: [.idleDisplaySleepDisabled, .idleSystemSleepDisabled, .latencyCritical],
                reason: reason
            )
        }
    }

    public func release() {
        lock.lock()
        let idToRelease = assertionID
        assertionID = 0
        let token = activityToken
        activityToken = nil
        lock.unlock()

        if idToRelease != 0 {
            IOPMAssertionRelease(idToRelease)
        }
        if let t = token {
            ProcessInfo.processInfo.endActivity(t)
        }
    }
}
