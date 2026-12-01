namespace Acta;

internal static class CodeExtensions
{
    extension<T>(T code)
        where T : struct, Enum
    {
        /// <summary>
        /// Whether the code is a member this build declares other than Unspecified, the zero of every code family, which
        /// stands for a value the build cannot read.
        /// </summary>
        public bool IsSpecified => !EqualityComparer<T>.Default.Equals(code, default) && Enum.IsDefined(code);
    }
}
