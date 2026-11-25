using System;
using System.Collections.Generic;
using itexam_v2.Common.Enums;
using itexam_v2.Services.Questions.Strategies;

namespace itexam_v2.Services.Questions
{
    public interface IQuestionStrategyFactory
    {
        IQuestionStrategy GetStrategy(QuestionType questionType);
    }

    /// <summary>
    /// Quản lý và cung cấp đúng Helper xử lý câu hỏi tương ứng với QuestionType.
    /// Khi muốn thêm loại câu hỏi thứ 6, chỉ cần đăng ký thêm 1 dòng vào Dictionary trong Constructor.
    /// </summary>
    public class QuestionStrategyFactory : IQuestionStrategyFactory
    {
        private readonly IDictionary<QuestionType, IQuestionStrategy> _strategies;

        public QuestionStrategyFactory()
        {
            var strategyList = new IQuestionStrategy[]
            {
                new SingleChoiceQuestionHelper(),
                new MultipleChoiceQuestionHelper(),
                new TrueFalseClusterQuestionHelper(),
                new FillInBlankDragDropHelper(),
                new MatchingQuestionHelper(),
                new OrderingQuestionHelper(),
                new CloudPracticeQuestionHelper()
            };

            _strategies = new Dictionary<QuestionType, IQuestionStrategy>();
            foreach (var strategy in strategyList)
            {
                _strategies[strategy.SupportedType] = strategy;
            }
        }

        public IQuestionStrategy GetStrategy(QuestionType questionType)
        {
            if (_strategies.TryGetValue(questionType, out IQuestionStrategy strategy))
            {
                return strategy;
            }

            throw new NotSupportedException($"Loại câu hỏi '{questionType}' chưa được đăng ký bộ xử lý (Strategy).");
        }
    }
}