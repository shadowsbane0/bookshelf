using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Books.Commands;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Jobs;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.JobTests
{
    [TestFixture]
    public class TaskManagerFixture : CoreTest<TaskManager>
    {
        private List<ScheduledTask> _upserted;

        [SetUp]
        public void Setup()
        {
            _upserted = new List<ScheduledTask>();

            Mocker.SetConstant<ICacheManager>(Mocker.Resolve<CacheManager>());

            Mocker.GetMock<IScheduledTaskRepository>()
                .Setup(s => s.All())
                .Returns(new List<ScheduledTask>());

            Mocker.GetMock<IScheduledTaskRepository>()
                .Setup(s => s.Upsert(It.IsAny<ScheduledTask>()))
                .Callback<ScheduledTask>(t => _upserted.Add(t))
                .Returns((ScheduledTask t) => t);
        }

        private void GivenRefreshAuthorInterval(int minutes)
        {
            Mocker.GetMock<IConfigFileProvider>()
                .SetupGet(s => s.RefreshAuthorInterval)
                .Returns(minutes);
        }

        private int RefreshAuthorTaskInterval()
        {
            Subject.Handle(new ApplicationStartedEvent());

            return _upserted.Single(t => t.TypeName == typeof(RefreshAuthorCommand).FullName).Interval;
        }

        [Test]
        public void should_use_default_refresh_author_interval()
        {
            GivenRefreshAuthorInterval(24 * 60);

            RefreshAuthorTaskInterval().Should().Be(1440);
        }

        [Test]
        public void should_use_configured_refresh_author_interval()
        {
            GivenRefreshAuthorInterval(10080);

            RefreshAuthorTaskInterval().Should().Be(10080);
        }

        [Test]
        public void zero_refresh_author_interval_disables_the_task()
        {
            GivenRefreshAuthorInterval(0);

            RefreshAuthorTaskInterval().Should().Be(0);
        }

        [Test]
        public void short_refresh_author_interval_is_raised_to_one_hour()
        {
            GivenRefreshAuthorInterval(10);

            RefreshAuthorTaskInterval().Should().Be(60);
        }

        [Test]
        public void configured_interval_overrides_the_stored_value_on_start()
        {
            GivenRefreshAuthorInterval(10080);

            Mocker.GetMock<IScheduledTaskRepository>()
                .Setup(s => s.All())
                .Returns(new List<ScheduledTask>
                {
                    new ScheduledTask { Id = 5, TypeName = typeof(RefreshAuthorCommand).FullName, Interval = 1440 }
                });

            RefreshAuthorTaskInterval().Should().Be(10080);
        }
    }
}
