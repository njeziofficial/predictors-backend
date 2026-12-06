using OctopusPrediction.Api.Services.Scraping;

namespace OctopusPrediction.Api.Tests;

// Goal and Sporting Life spell La Liga's clubs their own way (seen 06/12/2026); each must land on
// the same fixture as Flashscore's spelling, which made the fixtures.
public class NewSourceNamesTests
{
    [Theory]
    // Flashscore           Goal                      Sporting Life
    [InlineData("Alaves", "Deportivo Alaves", "Alavés")]
    [InlineData("Ath Bilbao", "Athletic Bilbao", "Athletic Club")]
    [InlineData("Atl. Madrid", "Atletico Madrid", "Atlético de Madrid")]
    [InlineData("Barcelona", "Barcelona", "Barcelona")]
    [InlineData("Celta Vigo", "Celta Vigo", "Celta de Vigo")]
    [InlineData("Dep. A Coruna", "Deportivo de A Coruna", "Deportivo de A Coruña")]
    [InlineData("Elche", "Elche", "Elche")]
    [InlineData("Espanyol", "Espanyol", "Espanyol")]
    [InlineData("Getafe", "Getafe", "Getafe")]
    [InlineData("Levante", "Levante", "Levante")]
    [InlineData("Malaga", "Malaga", "Málaga")]
    [InlineData("Osasuna", "Osasuna", "Osasuna")]
    [InlineData("Racing Santander", "Racing Santander", "Racing de Santander")]
    [InlineData("Rayo Vallecano", "Rayo Vallecano", "Rayo Vallecano")]
    [InlineData("Betis", "Real Betis", "Real Betis")]
    [InlineData("Real Madrid", "Real Madrid", "Real Madrid")]
    [InlineData("Real Sociedad", "Real Sociedad", "Real Sociedad")]
    [InlineData("Sevilla", "Sevilla", "Sevilla")]
    [InlineData("Valencia", "Valencia", "Valencia")]
    [InlineData("Villarreal", "Villarreal", "Villarreal")]
    public void Same_club_same_slug(string flashscore, string goal, string sportingLife)
    {
        var expected = TeamNameNormalizer.Slug(flashscore);
        Assert.Equal(expected, TeamNameNormalizer.Slug(goal));
        Assert.Equal(expected, TeamNameNormalizer.Slug(sportingLife));
    }
}
