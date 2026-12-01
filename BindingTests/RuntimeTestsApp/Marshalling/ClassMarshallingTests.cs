// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests for class/struct marshalling: instantiation, property access, method calls,
/// SafeHandle lifecycle, and ownership patterns.
/// </summary>
public class ClassMarshallingTests : TestBase
{
    public ClassMarshallingTests(TestResults results) : base(results) { }

    #region Animal Class (via factory function)

    public void TestAnimalCreation()
    {
        using var animal = TestLibFunctions.CreateAnimal("Rex", "Bark");
        AssertNotNull(animal, "CreateAnimal(Rex, Bark): result");
        AssertEqual("Rex", animal.Name, "CreateAnimal(Rex, Bark): initial name");
        AssertEqual("Bark", animal.Sound, "CreateAnimal(Rex, Bark): initial sound");

        var speech = animal.GetSpeak();
        AssertNotNull(speech, "Animal.GetSpeak before mutation: result");
        AssertTrue(speech.Contains("Bark"), "Animal.GetSpeak before mutation: contains Bark");
        var description = animal.GetDescribe();
        AssertNotNull(description, "Animal.GetDescribe before mutation: result");
        AssertTrue(description.Contains("Rex"), "Animal.GetDescribe before mutation: contains Rex");

        animal.Name = "Buddy";
        animal.Sound = "Woof";
        AssertEqual("Buddy", animal.Name, "Animal.Name after mutation");
        AssertEqual("Woof", animal.Sound, "Animal.Sound after mutation");
        AssertTrue(animal.GetDescribe().Contains("Buddy"), "Animal.GetDescribe after mutation: contains Buddy");
        AssertTrue(animal.GetSpeak().Contains("Woof"), "Animal.GetSpeak after mutation: contains Woof");
    }

    public void TestAnimalUnicodeProperties()
    {
        // Test unicode in class string properties
        var animal = TestLibFunctions.CreateAnimal("犬", "ワン");

        var name = animal.Name.ToString();
        AssertEqual("犬", name, "Unicode name property");

        var sound = animal.Sound.ToString();
        AssertEqual("ワン", sound, "Unicode sound property");

        TestLogger.Info("Animal unicode properties passed");
    }

    #endregion

    #region UniqueResource (via public constructor)

    public void TestUniqueResourceCreation()
    {
        using var resource = TestLibFunctions.CreateUniqueResource(42);
        AssertNotNull(resource, "CreateUniqueResource(42): result");
        AssertEqual(42, resource.Id, "CreateUniqueResource(42): Id");
        AssertEqual(42, TestLibFunctions.BorrowResource(resource), "BorrowResource: observes the factory-created Id");
    }

    public void TestUniqueResourceConstructor()
    {
        // Test the public constructor directly
        var resource = new UniqueResource(99);
        var id = resource.Id;
        AssertEqual(99, id, "UniqueResource constructor Id");
        TestLogger.Info($"UniqueResource constructor with Id={id}");
    }

    #endregion

    #region MutableProps Struct (property get/set)

    public void TestMutablePropsCreation()
    {
        using var props = new MutableProps(42, "TestName");
        AssertEqual(42, props.Value, "MutableProps initial value");
        AssertEqual("TestName", props.Name, "MutableProps initial name");

        props.Value = 99;
        props.Name = "Modified";
        AssertEqual(99, props.Value, "MutableProps after mutation: value");
        AssertEqual("Modified", props.Name, "MutableProps after mutation: name");
    }

    #endregion

    #region StaticMethods (static method calls)

    public void TestStaticMethodGetSet()
    {
        StaticMethods.SetStoredValue(42);
        AssertEqual(42, StaticMethods.GetStoredValue(), "StaticMethods after setting 42");

        StaticMethods.SetStoredValue(0);
        AssertEqual(1, StaticMethods.IncrementAndGet(), "StaticMethods first increment from zero");
        AssertEqual(2, StaticMethods.IncrementAndGet(), "StaticMethods second increment from zero");
    }

    #endregion

    #region Multiple Instances

    public void TestMultipleAnimalInstances()
    {
        // Create multiple independent instances
        var cat = TestLibFunctions.CreateAnimal("Cat", "Meow");
        var dog = TestLibFunctions.CreateAnimal("Dog", "Woof");

        // Verify they're independent
        AssertEqual("Cat", cat.Name.ToString(), "Cat name");
        AssertEqual("Dog", dog.Name.ToString(), "Dog name");

        // Modify one, check the other is unaffected
        cat.Name = new SwiftString("Kitty");
        AssertEqual("Kitty", cat.Name.ToString(), "Cat renamed");
        AssertEqual("Dog", dog.Name.ToString(), "Dog unaffected");

        TestLogger.Info("Multiple instances are independent");
    }

    #endregion

    #region SafeHandle Lifecycle

    public void TestPayloadDisposePreventsFurtherAccess()
    {
        var animal = TestLibFunctions.CreateAnimal("Ephemeral", "Poof");
        AssertEqual("Ephemeral", animal.Name, "Animal.Name before disposal");
        AssertNotNull(animal.GetSpeak(), "Animal.GetSpeak before disposal");

        animal.Dispose();

        AssertThrows<ObjectDisposedException>(() => { _ = animal.Name; }, "Animal.Name after disposal");
        AssertThrows<ObjectDisposedException>(() => { _ = animal.GetSpeak(); }, "Animal.GetSpeak after disposal");
    }

    #endregion

    #region GC Survival

    public void TestClassSurvivesGCPressure()
    {
        var animal = TestLibFunctions.CreateAnimal("Survivor", "Roar");

        // Create GC pressure
        CreateGCPressure(5000);

        // Object should still be accessible
        var name = animal.Name.ToString();
        AssertEqual("Survivor", name, "Object survives GC pressure");

        var speak = animal.GetSpeak();
        AssertNotNull(speak, "Methods work after GC pressure");

        TestLogger.Info("Class survives GC pressure");
    }

    public void TestMultipleObjectsGCPressure()
    {
        // Create several objects, apply GC pressure, verify all survive
        var objects = new List<Animal>();
        for (int i = 0; i < 10; i++)
        {
            objects.Add(TestLibFunctions.CreateAnimal($"Animal{i}", $"Sound{i}"));
        }

        CreateGCPressure(5000);

        for (int i = 0; i < 10; i++)
        {
            var name = objects[i].Name.ToString();
            AssertEqual($"Animal{i}", name, $"Object {i} survives GC");
        }

        TestLogger.Info("Multiple objects survive GC pressure");
    }

    #endregion

    #region Three-Level Class Hierarchy (Puppy)

    public void TestPuppyCreation()
    {
        using var puppy = new Puppy("Max", "Poodle", "Bone");
        AssertNotNull(puppy, "Puppy constructor: result");
        AssertEqual("Max", puppy.Name.ToString(), "Puppy.Name inherited from Animal");
        AssertEqual("Poodle", puppy.Breed.ToString(), "Puppy.Breed inherited from Dog");
        AssertEqual("Bone", puppy.ToyName.ToString(), "Puppy.ToyName declared on Puppy");

        var description = puppy.GetDescribe();
        AssertTrue(description.Contains("Puppy"), "Puppy.GetDescribe: dispatch reaches Puppy");
        AssertTrue(description.Contains("Max"), "Puppy.GetDescribe: name");
        AssertTrue(description.Contains("Bone"), "Puppy.GetDescribe: toy");
        var play = puppy.GetPlay();
        AssertTrue(play.Contains("Max"), "Puppy.GetPlay: name");
        AssertTrue(play.Contains("Bone"), "Puppy.GetPlay: toy");
    }

    #endregion

    #region Factory-Only Class (Token)

    public void TestTokenCreation()
    {
        using var token = TestLibFunctions.CreateToken("secret");
        AssertNotNull(token, "CreateToken(secret): result");
        AssertEqual("secret", token.Value.ToString(), "CreateToken(secret): Value");
        AssertEqual("Token(secret)", token.GetDescribe(), "CreateToken(secret): description");
    }

    #endregion
}
