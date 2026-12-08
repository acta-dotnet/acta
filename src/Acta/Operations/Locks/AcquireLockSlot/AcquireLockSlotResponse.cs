namespace Acta;

/// <summary>
/// The slot's hold, its token carrying the slot's number; null when none was taken. LostRace says a slot was free
/// and a racer took it first, so another slot may still be free; without it every slot was held.
/// </summary>
internal readonly struct AcquireLockSlotResponse
{
    public readonly LockToken? Token;
    public readonly bool LostRace;

    public AcquireLockSlotResponse(LockToken? Token, bool LostRace)
    {
        this.Token = Token;
        this.LostRace = LostRace;
    }
}
