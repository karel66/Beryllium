using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

namespace Beryllium.Tests
{
    public sealed class ChangeTimeTests
    {
        [Theory]
        [InlineData(EdirEventType.AddValue, true)]
        [InlineData(EdirEventType.DeleteAttribute, true)]
        [InlineData(EdirEventType.CreateEntry, true)]
        [InlineData(EdirEventType.DeleteValue, false)]
        [InlineData(EdirEventType.RenameEntry, false)]
        [InlineData(EdirEventType.MoveSourceEntry, false)]
        public void Old_timestamps_are_not_taken_as_the_change_time(EdirEventType type, bool isChangeTime) =>
            Assert.Equal(isChangeTime, EventClassifier.TimestampIsChangeTime((int)type));
    }
}