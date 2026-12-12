namespace Trainer;

public static partial class RulesExports
{
    public static partial int Available(int capacity, int booked) =>
        capacity is >= 1 and <= 500 && booked >= 0 && booked <= capacity ? capacity - booked : -1;
}
