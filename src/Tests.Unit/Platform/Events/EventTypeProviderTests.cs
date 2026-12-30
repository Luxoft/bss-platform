using Bss.Platform.Events;

using FluentAssertions;

using Xunit;

namespace Tests.Unit.Platform.Events
{
    public interface IRoutingTestEvent;

    public sealed class RoutingCreated : IRoutingTestEvent;

    public sealed class RoutingCancelled : IRoutingTestEvent;

    public interface IDuplicateNameEvent;

    public sealed class DuplicateName : IDuplicateNameEvent;

    public class EventTypeProviderTests
    {
        private static EventTypeProvider<object, object> Create() => new();

        [Fact]
        public void Single_registration_overrides_bulk_registration_regardless_of_order()
        {
            var bulkFirst = Create();
            bulkFirst.AddInputEvents<IRoutingTestEvent>("IN.").AddInputEvent<RoutingCreated>("custom.created");
            var singleFirst = Create();
            singleFirst.AddInputEvent<RoutingCreated>("custom.created").AddInputEvents<IRoutingTestEvent>("IN.");

            foreach (var provider in new[] { bulkFirst, singleFirst })
            {
                provider.Validate();
                provider.InputEvents.Should().BeEquivalentTo(
                    new Dictionary<Type, string>
                    {
                        [typeof(RoutingCreated)] = "custom.created",
                        [typeof(RoutingCancelled)] = "IN.RoutingCancelled"
                    });
            }
        }

        [Fact]
        public void Repeated_bulk_registration_keeps_the_first_routing_key()
        {
            var provider = Create();

            provider.AddOutputEvents<IRoutingTestEvent>("A.").AddOutputEvents<IRoutingTestEvent>("B.");

            provider.Validate();
            provider.OutputEvents[typeof(RoutingCreated)].Should().Be("A.RoutingCreated");
        }

        [Fact]
        public void Repeated_single_registration_of_a_type_throws()
        {
            var provider = Create();
            provider.AddOutputEvent<RoutingCreated>("first");

            var act = () => provider.AddOutputEvent<RoutingCreated>("second");

            act.Should().Throw<ArgumentException>().WithMessage("*RoutingCreated*first*");
        }

        [Fact]
        public void Two_types_with_one_routing_key_fail_validation()
        {
            var provider = Create();
            provider.AddInputEvent<RoutingCreated>("orders").AddInputEvent<RoutingCancelled>("orders");

            var act = provider.Validate;

            act.Should().Throw<InvalidOperationException>().WithMessage("*'orders'*RoutingCreated*RoutingCancelled*");
        }

        [Fact]
        public void Bulk_types_with_the_same_name_fail_validation()
        {
            var provider = Create();
            provider.AddOutputEvents<IDuplicateNameEvent>("EXT.");

            var act = provider.Validate;

            act.Should().Throw<InvalidOperationException>().WithMessage("*'EXT.DuplicateName'*");
        }

        [Fact]
        public void Single_registration_colliding_with_a_bulk_key_fails_validation()
        {
            var provider = Create();
            provider.AddOutputEvents<IRoutingTestEvent>("EXT.").AddOutputEvent<RoutingCancelled>("EXT.RoutingCreated");

            var act = provider.Validate;

            act.Should().Throw<InvalidOperationException>();
        }

        [Fact]
        public void A_type_may_use_the_same_routing_key_for_input_and_output()
        {
            var provider = Create();

            provider.AddInputEvent<RoutingCreated>("orders.created").AddOutputEvent<RoutingCreated>("orders.created");

            provider.Invoking(x => x.Validate()).Should().NotThrow();
        }
    }
}

namespace Tests.Unit.Platform.Events.Other
{
    public sealed class DuplicateName : IDuplicateNameEvent;
}
