namespace TerraScale.Sdk;

public static partial class OutcomeExtensions
{
    extension<T>(LeaseJobOutcome<T> outcome)
    {
        public bool IsLeased => outcome switch
        {
            JobLease<T> => true,
            NoJobAvailable => false,
            ApiFailure => false,
        };

        public ApiFailure? Failure => outcome switch
        {
            JobLease<T> => null,
            NoJobAvailable => null,
            ApiFailure failure => failure,
        };

        public TResult Match<TResult>(
            Func<JobLease<T>, TResult> onLeased,
            Func<NoJobAvailable, TResult> onEmpty,
            Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onLeased);
            ArgumentNullException.ThrowIfNull(onEmpty);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                JobLease<T> leased => onLeased(leased),
                NoJobAvailable empty => onEmpty(empty),
                ApiFailure failure => onFailure(failure),
            };
        }
    }
}
